/// The sync store calls (`LibDB.SyncStore`) between private copies of the test store, each at a
/// path of its own. The exchange around them is Dark, and tested there
/// (`packages/darklang/tests/cli/sync.dark`); the property test here plays its protocol over the
/// same calls, with messages lost, repeated and replayed.
module Tests.SyncStore

open Expecto
open Microsoft.Data.Sqlite

open Prelude
open TestUtils.TestUtils

module PT = LibExecution.ProgramTypes
module S = LibDB.SyncStore
module Sqlite = LibDB.Sqlite
module Batch = LibDB.PreparedBatch

let private mainId = string PT.BranchId.Main

let private openAt (store : string) : SqliteConnection =
  Sqlite.openConnection (Sqlite.connStringFor store)

let private execAt (store : string) (sql : string) (ps : List<string * obj>) : unit =
  use conn = openAt store
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (k, v) in ps do
    cmd.Parameters.AddWithValue(k, v) |> ignore<SqliteParameter>
  cmd.ExecuteNonQuery() |> ignore<int>

let private rowsAt
  (store : string)
  (sql : string)
  (ps : List<string * obj>)
  (read : SqliteDataReader -> 'a)
  : List<'a> =
  use conn = openAt store
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (k, v) in ps do
    cmd.Parameters.AddWithValue(k, v) |> ignore<SqliteParameter>
  use reader = cmd.ExecuteReader()
  Sqlite.readRows read reader

let private countAt
  (store : string)
  (sql : string)
  (ps : List<string * obj>)
  : int64 =
  rowsAt store sql ps (fun r -> r.GetInt64 0)
  |> List.tryHead
  |> Option.defaultValue 0L

let private idOf (store : string) : string =
  rowsAt store "SELECT value FROM config_v0 WHERE key = 'instance.id'" [] (fun r ->
    r.GetString 0)
  |> List.tryHead
  |> Option.defaultValue ""

let private loc (name : string) : PT.ItemLocation =
  { owner = "Tests"; modules = [ "Synced" ]; name = name }

let private fnLoc (name : string) : PT.PackageLocation =
  PT.PackageLocation.Fn(loc name)

/// A fn under <param name> returning <param n>, as the two ops that add and name it.
let private fnOps (name : string) (n : int64) : List<PT.PackageOp> =
  let fn =
    { testPackageFn [] (NEList.singleton "unit") PT.TInt64 (PT.EInt64(gid (), n)) with
        hash = PT.Hash(System.Guid.NewGuid().ToString("N") + $"{n:x16}") }
  [ PT.PackageOp.AddFn fn
    PT.PackageOp.SetName(loc name, PT.Reference.PackageFn fn.hash, None) ]

/// A fn under <param name> calling the fn <param callee> (a hash), as the two ops that add and name
/// it.
let private callerOps
  (name : string)
  (callee : string)
  (n : int64)
  : List<PT.PackageOp> =
  let call =
    PT.EApply(
      gid (),
      PT.EFnName(gid (), PT.NameResolution.ok (PT.FQFnName.fqPackage callee), [], []),
      [],
      NEList.singleton (PT.EInt64(gid (), n))
    )
  let fn =
    { testPackageFn [] (NEList.singleton "unit") PT.TInt64 call with
        hash = PT.Hash(System.Guid.NewGuid().ToString("N") + $"{n:x16}") }
  [ PT.PackageOp.AddFn fn
    PT.PackageOp.SetName(loc name, PT.Reference.PackageFn fn.hash, None) ]

/// Write in one transaction of <param store>'s own, the way an action does.
let private inTx (store : string) (f : Batch.Ctx -> 'a) : 'a =
  use conn = openAt store
  use tx = conn.BeginTransaction()
  let ctx = Batch.newCtx conn
  let r =
    try
      f ctx
    finally
      Batch.disposeCtx ctx
  tx.Commit()
  r

/// Author <param ops> into <param branch>'s draft on <param store> and fold them. The ids of the
/// new ones.
let private authorOn
  (store : string)
  (branch : PT.BranchId)
  (ops : List<PT.PackageOp>)
  : List<string> =
  inTx store (fun ctx ->
    LibDB.Inserts.storeAndFoldOn
      ctx
      branch
      "op"
      (fun _ -> LibDB.OriginTs.next ())
      (fun _ -> None)
      ops)
  |> List.map (fun op -> string (LibDB.Inserts.computeOpHash op))

let private author (store : string) (ops : List<PT.PackageOp>) : List<string> =
  authorOn store PT.BranchId.Main ops

/// The branches off main <param store> can still work on.
let private liveBranches (store : string) : List<string> =
  rowsAt
    store
    "SELECT id FROM branches WHERE id <> $m AND merged_at IS NULL AND archived_at IS NULL ORDER BY id"
    [ "$m", box mainId ]
    (fun r -> r.GetString 0)

/// The ops in <param store>'s main draft that define nothing.
let private mainDraftNaming (store : string) : List<string> =
  rowsAt
    store
    "SELECT id FROM package_ops
     WHERE commit_hash IS NULL AND branch_id = $b AND op_kind NOT LIKE 'add-%'"
    [ "$b", box mainId ]
    (fun r -> r.GetString 0)

/// Drop the main draft's ops <param ids> and what they wrote, as a discard does.
let private discard (store : string) (ids : List<string>) : unit =
  inTx store (fun ctx ->
    let json = Sqlite.jsonStrings ids
    LibDB.Layers.dropRowsOf
      ctx
      PT.BranchId.Main
      "op_id IN (SELECT value FROM json_each($ids))"
      (fun cmd -> Batch.p cmd "$ids" json)
    use cmd = ctx.conn.CreateCommand()
    cmd.CommandText <-
      "DELETE FROM package_ops
       WHERE branch_id = $b AND commit_hash IS NULL AND id IN (SELECT value FROM json_each($ids))"
    cmd.Parameters.AddWithValue("$b", mainId) |> ignore<SqliteParameter>
    cmd.Parameters.AddWithValue("$ids", json) |> ignore<SqliteParameter>
    cmd.ExecuteNonQuery() |> ignore<int>)

/// Commit <param only> of <param store>'s main draft (all of it for None) under <param hash>, as
/// settling a conflict commits just what it wrote. Nothing when none of it is in the draft.
let private commitOnlyAs
  (store : string)
  (hash : string)
  (message : string)
  (only : Option<List<string>>)
  : unit =
  inTx store (fun ctx ->
    let exec (sql : string) (ps : List<string * obj>) =
      use cmd = ctx.conn.CreateCommand()
      cmd.CommandText <- sql
      for (k, v) in ps do
        cmd.Parameters.AddWithValue(k, v) |> ignore<SqliteParameter>
      cmd.ExecuteNonQuery()
    let moved =
      match only with
      | None ->
        exec
          "UPDATE package_ops SET commit_hash = $h WHERE branch_id = $b AND commit_hash IS NULL"
          [ "$h", box hash; "$b", box mainId ]
      | Some ids ->
        exec
          "UPDATE package_ops SET commit_hash = $h
           WHERE branch_id = $b AND commit_hash IS NULL
             AND id IN (SELECT value FROM json_each($ids))"
          [ "$h", box hash; "$b", box mainId; "$ids", box (Sqlite.jsonStrings ids) ]
    if moved > 0 then
      exec
        "INSERT INTO commits (hash, branch_id, message, origin_ts) VALUES ($h, $b, $m, $ts)"
        [ "$h", box hash
          "$b", box mainId
          "$m", box message
          "$ts", box (LibDB.OriginTs.next ()) ]
      |> ignore<int>
      LibDB.Layers.commitRowsOf
        ctx
        PT.BranchId.Main
        "op_id IN (SELECT id FROM package_ops WHERE branch_id = $branch AND commit_hash = $hash)"
        (fun cmd -> Batch.p cmd "$hash" hash))

/// Commit <param store>'s whole main draft under <param hash>. Nothing when the draft is empty.
let private commitAs (store : string) (hash : string) (message : string) : unit =
  commitOnlyAs store hash message None

let private commit (store : string) (message : string) : unit =
  commitAs store (System.Guid.NewGuid().ToString("N")) message

/// <param count> copies of the test store, each with an instance id of its own. Drafts that tests
/// run before left in the test store are committed first, alike in every copy: a test starts from
/// stores that agree and hold no draft.
let private withStores (count : int) (run : List<string> -> 'a) : 'a =
  let directory = System.IO.Directory.CreateTempSubdirectory("sync-store-")
  let pathOf (i : int) = System.IO.Path.Combine(directory.FullName, $"{i}.db")
  let copy (source : string) (target : string) =
    match Sqlite.Backup.toTestBaseline source target with
    | Error error -> failtest $"{error}"
    | Ok() -> ()
  copy Sqlite.currentDbPath (pathOf 1)
  commitAs (pathOf 1) "before" "what the test store held"
  let stores =
    [ 1..count ]
    |> List.map (fun i ->
      let path = pathOf i
      if i > 1 then copy (pathOf 1) path
      execAt
        path
        "INSERT OR REPLACE INTO config_v0 (key, value) VALUES ('instance.id', $id)"
        [ "$id", box (string (System.Guid.NewGuid())) ]
      path)
  try
    run stores
  finally
    SqliteConnection.ClearAllPools()
    try
      directory.Delete true
    with _ ->
      ()

let private fnAt (store : string) (name : string) : Option<string> =
  rowsAt store "SELECT item_hash FROM locations
     WHERE owner = 'Tests' AND modules = 'Synced' AND name = $n AND branch_id = $b AND live = 1
     ORDER BY draft DESC LIMIT 1" [ "$n", box name; "$b", box mainId ] (fun r ->
    r.GetString 0)
  |> List.tryHead
  |> Option.filter (fun h -> h <> "")

/// The fn committed under <param name> on <param store>'s main, not one still in its draft.
let private committedFnAt (store : string) (name : string) : Option<string> =
  rowsAt store "SELECT item_hash FROM locations
     WHERE owner = 'Tests' AND modules = 'Synced' AND name = $n AND branch_id = $b AND live = 1
       AND draft = 0" [ "$n", box name; "$b", box mainId ] (fun r -> r.GetString 0)
  |> List.tryHead
  |> Option.filter (fun h -> h <> "")

let private waitingAt (store : string) : int64 =
  countAt
    store
    "SELECT COUNT(*) FROM sync_waiting w JOIN package_ops p ON p.rowid = w.seq"
    []

/// The names on <param store>'s main that point at a fn it doesn't hold.
let private danglingAt (store : string) : List<string> =
  rowsAt
    store
    "SELECT name FROM locations l
     WHERE owner = 'Tests' AND modules = 'Synced' AND branch_id = $b AND live = 1
       AND item_hash <> '' AND item_type = 'fn'
       AND NOT EXISTS (SELECT 1 FROM package_functions f WHERE f.hash = l.item_hash)"
    [ "$b", box mainId ]
    (fun r -> r.GetString 0)

let private applyAt (store : string) (changes : S.Changes) : S.Applied =
  match S.apply store changes [] with
  | Ok a -> a
  | Error e -> failtest $"apply failed: {e}"

let private since (store : string) (c : S.Cursor) =
  S.changesSince store c "elsewhere" [] 10000L

let private mainDraft (store : string) : List<string> =
  rowsAt
    store
    "SELECT id FROM package_ops WHERE commit_hash IS NULL AND branch_id = $b"
    [ "$b", box mainId ]
    (fun r -> r.GetString 0)


let whatArrivesAppliesOnce =
  testCase "what one store sends applies to another once"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "once" 1L)
      let changes = since a start
      let first = applyAt b changes
      let again = applyAt b changes
      Expect.equal first.ops 2L "the fn and its name"
      Expect.equal (fnAt b "once") (fnAt a "once") "the name resolves there"
      Expect.equal again.ops 0L "the second time takes no op"
      Expect.equal again.entries 0L "and no journal entry")

let aDiscardTravels =
  testCase "a discarded draft is removed from the other store"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let added = author a (fnOps "gone" 2L)
      let first = since a start
      discard a added
      let second = since a first.upTo
      let _ = applyAt b first
      Expect.isSome (fnAt b "gone") "it arrived"
      let after = applyAt b second
      Expect.equal after.dropped 2L "both ops went"
      Expect.isNone (fnAt b "gone") "and the name with them"
      let again = applyAt b second
      Expect.equal again.dropped 0L "a removal applies once")

let aCommitOutlivesADiscardElsewhere =
  testCase
    "a draft committed on one store and discarded on another stays committed on both"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let added = author a (fnOps "both" 3L)
      let first = since a start
      let bStart = S.cursor b
      let _ = applyAt b first
      commit b "keep"
      let fromB = since b bStart
      discard a added
      let fromA = since a first.upTo
      let _ = applyAt a fromB
      let _ = applyAt b fromA
      let committed store =
        countAt
          store
          "SELECT COUNT(*) FROM package_ops
           WHERE id IN (SELECT value FROM json_each($ids)) AND commit_hash IS NOT NULL"
          [ "$ids", box (Sqlite.jsonStrings added) ]
      Expect.equal (committed b) 2L "b keeps the committed op"
      Expect.equal (committed a) 2L "a takes the commit back")

let draftsStayWithTheirOwner =
  testCase "a draft that came from another person's store stays where it is"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, hub = stores[0], stores[1]
      let fromA = (S.changesSince a (S.cursor a) "x" [] 1L).from
      let start = S.cursor a
      let added = author a (fnOps "draft" 4L)
      let first = since a start
      commit a "sync"
      let second = since a first.upTo
      let hubStart = S.cursor hub
      let _ = applyAt hub first
      let hidden = S.changesSince hub hubStart "someone" [ fromA ] 10000L
      let shown = S.changesSince hub hubStart "someone" [] 10000L
      Expect.isEmpty hidden.ops "another person gets none of the draft"
      Expect.equal
        (List.length shown.ops)
        2
        "the owner's other stores get all of it"
      let _ = applyAt hub second
      let committed = S.changesSince hub hubStart "someone" [ fromA ] 10000L
      let ids = committed.ops |> List.map (fun o -> o.id) |> Set.ofList
      Expect.isTrue
        (Set.isSubset (Set.ofList added) ids)
        "committed, it goes to everyone")

let firstContactSendsWhatIsMissing =
  testCase "first contact sends only what the other store lacks"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let have = S.holdings b
      Expect.isEmpty
        (S.changesFor a (S.holdings a) []).ops
        "nothing for a store's own copy"
      let _ = author a (fnOps "fresh" 5L)
      let changes = S.changesFor a have []
      Expect.equal (List.length changes.ops) 2 "just the new fn and its name"
      Expect.equal
        (match S.apply b changes [] with
         | Ok a -> a.ops
         | Error _ -> -1L)
        2L
        "and they apply")

/// Everything after <param c>, one journal entry a page.
let rec private pages
  (store : string)
  (c : S.Cursor)
  (acc : List<S.Changes>)
  : List<S.Changes> =
  let page = S.changesSince store c "elsewhere" [] 1L
  if page.more then
    pages store page.upTo (page :: acc)
  else
    List.rev (page :: acc)

let pagesAddUpToTheWhole =
  testCase "changes taken a page at a time add up to the whole"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "p1" 6L @ fnOps "p2" 7L @ fnOps "p3" 8L)
      let all = pages a start []
      Expect.isGreaterThan (List.length all) 3 "one entry a page"
      let took = all |> List.sumBy (fun page -> (applyAt b page).ops)
      Expect.equal took 6L "every op, once"
      for name in [ "p1"; "p2"; "p3" ] do
        Expect.equal (fnAt b name) (fnAt a name) $"{name} resolves")

let trimKeepsTheLatestEntry =
  testCase "a trim drops replaced journal entries and keeps the latest of each row"
  <| fun () ->
    withStores 1 (fun stores ->
      let a = stores[0]
      let _ = author a (fnOps "trimmed" 9L)
      let _ = author a (fnOps "trimmed" 10L)
      commit a "trim"
      let replaced () =
        countAt
          a
          "SELECT COUNT(*) FROM sync_journal j
           WHERE EXISTS (SELECT 1 FROM sync_journal k WHERE k.key = j.key AND k.seq > j.seq)"
          []
      let rows () = countAt a "SELECT COUNT(DISTINCT key) FROM sync_journal" []
      let before = rows ()
      Expect.isGreaterThan
        (replaced ())
        0L
        "the commit replaced the draft's entries"
      let dropped = S.trim a (S.cursor a).journal
      Expect.isGreaterThan dropped 0L "some went"
      Expect.equal (replaced ()) 0L "every replaced entry went"
      Expect.equal (rows ()) before "every row still has its latest")


let private addBlob (store : string) (text : string) : string =
  let bytes = System.Text.Encoding.UTF8.GetBytes text
  let hash =
    System.Security.Cryptography.SHA256.HashData bytes
    |> System.Convert.ToHexString
    |> String.toLowercase
  execAt
    store
    "INSERT OR IGNORE INTO package_blobs (hash, length, bytes) VALUES ($h, $l, $b)"
    [ "$h", box hash; "$l", box (int64 bytes.Length); "$b", box bytes ]
  hash

let private hasBlob (store : string) (hash : string) : bool =
  countAt
    store
    "SELECT COUNT(*) FROM package_blobs WHERE hash = $h"
    [ "$h", box hash ] = 1L

let aBlobAddedAfterASweepTravels =
  testCase "a blob added after a sweep dropped the newest one still travels"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let kept = addBlob a "sync blob kept"
      let swept = addBlob a "sync blob swept"
      let first = since a start
      let _ = applyAt b first
      Expect.isTrue (hasBlob b swept) "both arrived"
      // what `Bytes.sweepOrphans` does to an unreferenced blob: the next one takes its rowid
      execAt a "DELETE FROM package_blobs WHERE hash = $h" [ "$h", box swept ]
      let later = addBlob a "sync blob after the sweep"
      let _ = applyAt b (since a first.upTo)
      Expect.isTrue (hasBlob b kept) "the first is still there"
      Expect.isTrue (hasBlob b later) "the one added after the sweep arrived")

let aBlobFromFirstContactTravelsOn =
  testCase "a blob that arrived on first contact travels on from there"
  <| fun () ->
    withStores 3 (fun stores ->
      let a, hub, b = stores[0], stores[1], stores[2]
      let blob = addBlob a "sync blob first contact"
      // as if made before the journal: no entry for it
      execAt a "DELETE FROM sync_journal WHERE kind = 'blob'" []
      let hubStart = S.cursor hub
      match S.apply hub (S.changesFor a (S.holdings hub) []) [] with
      | Error e -> failtest $"{e}"
      | Ok _ -> ()
      let _ = applyAt b (S.changesSince hub hubStart "b" [] 10000L)
      Expect.isTrue (hasBlob b blob) "b has it from the hub")

let oneOpCommittedOnTwoStoresEndsInOneCommit =
  testCase "a draft committed on two stores apart ends in the same commit on both"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let aStart, bStart = S.cursor a, S.cursor b
      let added =
        [ 11L; 12L; 13L ] |> List.collect (fun n -> author a (fnOps $"twice{n}" n))
      let _ = applyAt b (since a aStart)
      let aNext = S.cursor a
      commit a "on a"
      commit b "on b"
      // both in the same millisecond
      for store in [ a; b ] do
        execAt
          store
          "UPDATE sync_journal SET at = 4102444800000 WHERE commit_hash IS NOT NULL"
          []
      let fromA, fromB = since a aNext, since b bStart
      let _ = applyAt b fromA
      let _ = applyAt a fromB
      let commitsOf store =
        rowsAt
          store
          "SELECT DISTINCT commit_hash FROM package_ops
           WHERE id IN (SELECT value FROM json_each($ids))"
          [ "$ids", box (Sqlite.jsonStrings added) ]
          (fun r -> r.GetString 0)
      Expect.equal (List.length (commitsOf a)) 1 "one commit holds them on a"
      Expect.equal (commitsOf a) (commitsOf b) "and the same one on b")

let anOlderEditThatArrivesLateShowsWhenTheNewerGoes =
  testCase
    "an older edit that arrives after a newer one is what shows once the newer is discarded"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let aStart, bStart = S.cursor a, S.cursor b
      let _ = author a (fnOps "late" 12L)
      let newer = author b (fnOps "late" 13L)
      let fromA = since a aStart
      let fromB = since b bStart
      let _ = applyAt a fromB
      let _ = applyAt b fromA
      Expect.equal (fnAt a "late") (fnAt b "late") "both show the newer one"
      discard b newer
      let _ = applyAt a (since b fromB.upTo)
      Expect.isSome (fnAt b "late") "b shows the older one again"
      Expect.equal (fnAt a "late") (fnAt b "late") "and so does a")


/// An older removal and an older binding that arrive after a newer removal leave the name removed.
let anOlderRemovalArrivingLateKeepsTheNewer =
  testCase "an older removal arriving after a newer one keeps the name removed"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let aStart = S.cursor a
      let _ = author a (fnOps "gone" 1L)
      commit a "first"
      let _ = applyAt b (since a aStart)
      let aMid = S.cursor a
      let h1 = fnAt a "gone" |> Option.defaultValue ""
      let _ = author a [ PT.PackageOp.Unbind(fnLoc "gone", Some(PT.Hash h1)) ]
      let _ = author a (fnOps "gone" 2L)
      commit a "older removal, then a binding"
      // not the same op as a's: ops are content-addressed
      let _ = author b [ PT.PackageOp.Unbind(fnLoc "gone", None) ]
      commit b "newest removal"
      let _ = applyAt b (since a aMid)
      Expect.equal (fnAt b "gone") None "the newest removal stands")

let aNameWaitsForItsFn =
  testCase "a name that arrives before its fn waits for it"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "early" 21L)
      let naming, rest =
        pages a start []
        |> List.partition (fun p ->
          p.ops |> List.exists (fun o -> not o.namings.IsEmpty))
      Expect.isNonEmpty naming "the name came on a page of its own"
      let first = naming |> List.map (applyAt b)
      Expect.isNone (fnAt b "early") "the name waits"
      Expect.equal
        (List.last first |> Option.map (fun a -> a.waiting))
        (Some 1L)
        "one op waits"
      let after = rest |> List.map (applyAt b)
      Expect.equal (fnAt b "early") (fnAt a "early") "and binds once its fn arrives"
      Expect.equal
        (List.last after |> Option.map (fun a -> a.waiting))
        (Some 0L)
        "nothing waits now"
      Expect.equal (waitingAt b) 0L "nor is kept waiting")

let aCallerWaitsForItsCallee =
  testCase "a fn whose callee hasn't arrived waits for it, and its name with it"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "callee" 22L)
      let callee = fnAt a "callee" |> Option.get
      let mid = S.cursor a
      let _ = author a (callerOps "caller" callee 1L)
      let first = applyAt b (since a mid)
      Expect.equal first.waiting 2L "the caller and its name wait"
      Expect.isNone (fnAt b "caller") "unbound while the callee is missing"
      let again = applyAt b (since a mid)
      Expect.equal again.waiting 2L "and keep waiting"
      let all = applyAt b (since a start)
      Expect.equal all.waiting 0L "nothing waits once the callee came"
      Expect.equal (fnAt b "caller") (fnAt a "caller") "the caller binds"
      Expect.equal (fnAt b "callee") (fnAt a "callee") "and so does the callee")

/// The hash a <fn fnOps> list adds.
/// <param ops>, their naming made on top of <param previous>, as an edit of what a store holds is.
let private onTopOf
  (previous : string)
  (ops : List<PT.PackageOp>)
  : List<PT.PackageOp> =
  ops
  |> List.map (fun op ->
    match op with
    | PT.PackageOp.SetName(l, t, _) when previous <> "" ->
      PT.PackageOp.SetName(l, t, Some(PT.Hash previous))
    | other -> other)

let private hashOf (ops : List<PT.PackageOp>) : PT.Hash =
  match ops with
  | PT.PackageOp.AddFn fn :: _ -> fn.hash
  | _ -> failtest "fnOps starts with the fn"

let aChangeMadeAfterAReadGoesNext =
  testCase "a change made after the changes were read goes with the next ones"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "early" 41L)
      let read = since a start
      let _ = author a (fnOps "late" 42L)
      let _ = applyAt b read
      Expect.isNone (fnAt b "late") "the late fn wasn't in what was read"
      let next = since a read.upTo
      Expect.equal (List.length next.ops) 2 "it is in the next changes"
      let _ = applyAt b next
      Expect.equal (fnAt b "late") (fnAt a "late") "and arrives")

let namesOfOneFnTravelOnTheirOwn =
  testCase
    "a third name for a fn under two leaves both, and an unbind takes only its own"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let ops = fnOps "twinA" 31L
      let hash = hashOf ops
      let (PT.Hash h) = hash
      let nameAs n = PT.PackageOp.SetName(loc n, PT.Reference.PackageFn hash, None)
      let _ = author a (ops @ [ nameAs "twinB" ])
      let first = since a start
      let _ = applyAt b first
      let _ = author a [ nameAs "twinC" ]
      let second = since a first.upTo
      let _ = applyAt b second
      for name in [ "twinA"; "twinB"; "twinC" ] do
        Expect.equal (fnAt b name) (Some h) $"{name} names the fn"
      let _ = author a [ PT.PackageOp.Unbind(fnLoc "twinA", Some hash) ]
      let _ = applyAt b (since a second.upTo)
      Expect.isNone (fnAt b "twinA") "the unbound name went"
      Expect.equal (fnAt b "twinB") (Some h) "twinB stays"
      Expect.equal (fnAt b "twinC") (Some h) "and so does twinC")

/// A peer whose clock runs ahead: what it sends sorts after anything this clock could stamp, so
/// taking it has to move this clock past it.
let anEditAfterAFastPeersStillWins =
  testCase "an edit made after taking a fast-clocked peer's version still wins"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let ahead =
        System.DateTime.UtcNow
          .AddMinutes(1.0)
          .ToString(
            "yyyy-MM-ddTHH:mm:ss.fffZ",
            System.Globalization.CultureInfo.InvariantCulture
          )
      let _ =
        inTx a (fun ctx ->
          LibDB.Inserts.storeAndFoldOn
            ctx
            PT.BranchId.Main
            "op"
            (fun _ -> ahead)
            (fun _ -> None)
            (fnOps "contested" 51L))
      let _ = applyAt b (since a start)
      Expect.equal (fnAt b "contested") (fnAt a "contested") "theirs landed"
      let mine = fnOps "contested" 52L
      let _ = author b mine
      let (PT.Hash h) = hashOf mine
      Expect.equal (fnAt b "contested") (Some h) "the edit made after it wins")

/// A peer whose clock runs four minutes ahead, inside what `hello` allows, and a name both stores
/// changed before hearing from the other: the fast clock's version wins on both, whichever was
/// really later, and the version it beats is seen arriving over it, so a conflict is recorded
/// rather than the other version lost without a word.
let aSkewedPeersWinIsSeen =
  testCase
    "a skewed peer's version of a name both changed wins on both, and is seen beating the other"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let startA, startB = S.cursor a, S.cursor b
      let ahead =
        System.DateTime.UtcNow
          .AddMinutes(4.0)
          .ToString(
            "yyyy-MM-ddTHH:mm:ss.fffZ",
            System.Globalization.CultureInfo.InvariantCulture
          )
      let fast = fnOps "skewed" 61L
      let _ =
        inTx a (fun ctx ->
          LibDB.Inserts.storeAndFoldOn
            ctx
            PT.BranchId.Main
            "op"
            (fun _ -> ahead)
            (fun _ -> None)
            fast)
      let _ = author b (fnOps "skewed" 62L)
      let fromA = since a startA
      let seen =
        S.incoming b fromA |> List.filter (fun i -> i.naming.name = "skewed")
      let _ = applyAt b fromA
      let _ = applyAt a (since b startB)
      let (PT.Hash h) = hashOf fast
      Expect.equal (fnAt a "skewed") (Some h) "the fast clock's version stays on a"
      Expect.equal (fnAt b "skewed") (Some h) "and wins on b"
      Expect.isTrue
        (seen |> List.exists (fun i -> Option.isSome i.held))
        "b sees it arrive over the version it held")

/// One store edits a name; another store's version of it only followed a change, and is stamped
/// later. The edit wins on both, whichever order they meet in.
let anEditBeatsAnotherStoresLaterFollowedCopy =
  testCase
    "an edit beats another store's later followed copy of the name, on both stores"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let startA, startB = S.cursor a, S.cursor b
      let later =
        System.DateTime.UtcNow
          .AddMinutes(4.0)
          .ToString(
            "yyyy-MM-ddTHH:mm:ss.fffZ",
            System.Globalization.CultureInfo.InvariantCulture
          )
      let edit = fnOps "edited" 71L
      let _ = author a edit
      let _ =
        inTx b (fun ctx ->
          LibDB.Inserts.storeAndFoldOn
            ctx
            PT.BranchId.Main
            "propagation"
            (fun _ -> later)
            (fun _ -> None)
            (fnOps "edited" 72L))
      let _ = applyAt b (since a startA)
      let _ = applyAt a (since b startB)
      let (PT.Hash h) = hashOf edit
      Expect.equal (fnAt a "edited") (Some h) "a keeps its edit"
      Expect.equal
        (fnAt b "edited")
        (Some h)
        "and b takes it over its own later followed copy")

/// One store edits a name while another removes it, the removal stamped later. Neither saw the
/// other: the edit stays on both, whichever order they meet in.
let anEditAndARemovalItNeverSawAgree =
  testCase "an edit and a later removal it never saw end the same on both stores"
  <| fun () ->
    withStores 2 (fun stores ->
      let a, b = stores[0], stores[1]
      let start = S.cursor a
      let _ = author a (fnOps "raced" 31L)
      commit a "base"
      let _ = applyAt b (since a start)
      let x = fnAt a "raced" |> Option.defaultValue ""
      let startA, startB = S.cursor a, S.cursor b
      let edit = onTopOf x (fnOps "raced" 32L)
      let _ = author a edit
      let _ = author b [ PT.PackageOp.Unbind(fnLoc "raced", Some(PT.Hash x)) ]
      let _ = applyAt b (since a startA)
      let _ = applyAt a (since b startB)
      Expect.equal (fnAt a "raced") (fnAt b "raced") "both stores keep the same"
      Expect.notEqual
        (fnAt a "raced")
        (Some x)
        "and neither went back to what both changed")

// ------------------
// the protocol, with faults
// ------------------

/// What happens to one message on its way.
type private Fault =
  | Delivered
  /// Lost before it applied: nothing moves.
  | LostBefore
  /// Applied, but the answer was lost: the cursor stays where it was.
  | LostAfter
  | Twice

/// A hub and its clients, as the Dark session keeps them: per client, how far into it the hub
/// holds everything, and how far into the hub it holds everything.
type private World =
  {
    hub : string
    clients : List<string>
    received : Map<string, S.Cursor>
    acked : Map<string, S.Cursor>
    /// Every page that was ever sent, to send again out of order.
    sent : List<string * S.Changes>
    /// Per client, the stores whose drafts the hub keeps from it: another person's.
    skip : Map<string, List<string>>
    /// How many times something arrived before what it needs.
    waited : int
  }

let private faultOf (rng : System.Random) : Fault =
  match rng.Next 10 with
  | 0 -> LostBefore
  | 1 -> LostAfter
  | 2 -> Twice
  | _ -> Delivered

let private deliver
  (rng : System.Random)
  (fault : Fault)
  (target : string)
  (changes : S.Changes)
  : bool =
  match fault with
  | LostBefore -> false
  | LostAfter ->
    applyAt target changes |> ignore<S.Applied>
    false
  | Delivered ->
    applyAt target changes |> ignore<S.Applied>
    true
  | Twice ->
    applyAt target changes |> ignore<S.Applied>
    applyAt target changes |> ignore<S.Applied>
    rng.Next 2 = 0

/// <param changes> as the hub keeps them from <param client>: its own ops are its person's, as
/// `Sync.Session.ownedBy` has it.
let private stampedBy (client : string) (changes : S.Changes) : S.Changes =
  { changes with
      ops =
        changes.ops
        |> List.map (fun o ->
          if o.person = "" then { o with person = idOf client } else o) }

/// <param changes> as <param client> keeps them from the hub: its own ops are no one else's, as
/// `Sync.Session.ownedHere` has it.
let private ownedAt (client : string) (changes : S.Changes) : S.Changes =
  { changes with
      ops =
        changes.ops
        |> List.map (fun o ->
          if o.person = idOf client then { o with person = "" } else o) }

/// One page from <param client> to the hub.
let private push
  (rng : System.Random)
  (fault : Fault)
  (w : World)
  (client : string)
  : World =
  let page = int64 (1 + rng.Next 40)
  let changes =
    S.changesSince client w.received[client] (idOf w.hub) [] page
    |> stampedBy client
  let moved = deliver rng fault w.hub changes
  { w with
      received = if moved then Map.add client changes.upTo w.received else w.received
      sent = (w.hub, changes) :: w.sent }

/// One page from the hub to <param client>.
let private pull
  (rng : System.Random)
  (fault : Fault)
  (w : World)
  (client : string)
  : World =
  let page = int64 (1 + rng.Next 40)
  let changes =
    S.changesSince w.hub w.acked[client] (idOf client) w.skip[client] page
    |> ownedAt client
  let moved = deliver rng fault client changes
  { w with
      acked = if moved then Map.add client changes.upTo w.acked else w.acked
      sent = (client, changes) :: w.sent }

/// A later page that overtakes an earlier one, either way between <param client> and the hub: it
/// applies, and the cursor stays where it was, as the earlier page is still to come.
let private ahead (rng : System.Random) (w : World) (client : string) : World =
  let skipped = int64 (1 + rng.Next 10)
  let page = int64 (1 + rng.Next 40)
  let (target, changes) =
    if rng.Next 2 = 0 then
      let from = { S.Cursor.journal = w.received[client].journal + skipped }
      (w.hub, S.changesSince client from (idOf w.hub) [] page |> stampedBy client)
    else
      let from = { S.Cursor.journal = w.acked[client].journal + skipped }
      (client,
       S.changesSince w.hub from (idOf client) w.skip[client] page |> ownedAt client)
  let applied = applyAt target changes
  Expect.equal (danglingAt target) [] "no name points at a fn that hasn't arrived"
  { w with
      sent = (target, changes) :: w.sent
      waited = if applied.waiting > 0L then w.waited + 1 else w.waited }

/// <param client> lost its place in the hub (a lost link file): it meets the hub as the first time.
let private rejoin (w : World) (client : string) : World =
  let changes =
    S.changesFor w.hub (S.holdings client) w.skip[client] |> ownedAt client
  match S.apply client changes [] with
  | Ok _ -> { w with acked = Map.add client changes.upTo w.acked }
  | Error e -> failtest $"{e}"

/// Each store drops the journal entries every store it syncs with holds, as the session does.
let private trimAll (w : World) : unit =
  for client in w.clients do
    S.trim client w.received[client].journal |> ignore<int64>
  let heldByAll = w.clients |> List.map (fun c -> w.acked[c].journal) |> List.min
  S.trim w.hub heldByAll |> ignore<int64>

/// Push and pull every client until a whole round moves nothing.
let rec private settle (w : World) (rounds : int) : World =
  let rng = System.Random 0
  let step (w : World) (client : string) =
    let rec drain (w : World) (go : World -> World) (cursorOf : World -> S.Cursor) =
      let w2 = go w
      if cursorOf w2 = cursorOf w then w2 else drain w2 go cursorOf
    let w =
      drain w (fun w -> push rng Delivered w client) (fun w -> w.received[client])
    drain w (fun w -> pull rng Delivered w client) (fun w -> w.acked[client])
  let before = w.clients |> List.map (fun c -> S.cursor c), S.cursor w.hub
  let w = w.clients |> List.fold step w
  let after = w.clients |> List.map (fun c -> S.cursor c), S.cursor w.hub
  if before = after || rounds = 0 then w else settle w (rounds - 1)

let private opsOf (store : string) : Set<string * string * string> =
  rowsAt
    store
    "SELECT id, branch_id, COALESCE(commit_hash, '') FROM package_ops"
    []
    (fun r -> (r.GetString 0, r.GetString 1, r.GetString 2))
  |> Set.ofList

let private namesOf (store : string) : Set<string * string> =
  rowsAt
    store
    "SELECT name, item_hash FROM locations l
     WHERE owner = 'Tests' AND modules = 'Synced' AND branch_id = $b AND live = 1
       AND NOT EXISTS (
         SELECT 1 FROM locations k
         WHERE k.owner = l.owner AND k.modules = l.modules AND k.name = l.name
           AND k.branch_id = l.branch_id AND k.live = 1 AND k.draft > l.draft)"
    [ "$b", box mainId ]
    (fun r -> (r.GetString 0, r.GetString 1))
  |> Set.ofList

/// The deprecations and docs live under the test's names.
let private notesOf (store : string) : Set<string * string * string * string> =
  let read (r : SqliteDataReader) =
    (r.GetString 0, r.GetString 1, r.GetString 2, r.GetString 3)
  let deprecations =
    rowsAt
      store
      "SELECT 'deprecation', name, item_hash, state FROM deprecations
       WHERE owner = 'Tests' AND modules = 'Synced' AND branch_id = $b AND live = 1"
      [ "$b", box mainId ]
      read
  let docs =
    rowsAt
      store
      "SELECT 'doc', name, kind || within, text FROM location_docs
       WHERE owner = 'Tests' AND modules = 'Synced' AND branch_id = $b AND live = 1"
      [ "$b", box mainId ]
      read
  Set.ofList (deprecations @ docs)

/// Every branch off main, and whether it is merged.
let private branchesOf (store : string) : Set<string * bool> =
  rowsAt
    store
    "SELECT id, merged_at IS NOT NULL FROM branches WHERE id <> $m"
    [ "$m", box mainId ]
    (fun r -> (r.GetString 0, r.GetBoolean 1))
  |> Set.ofList

/// Make a branch off main on <param client>, work on one it can still work on, or merge one into
/// main, as `branch create`, an edit there and `merge` do. The ids of the ops it authored.
let private branchStep
  (rng : System.Random)
  (client : string)
  (names : List<string>)
  (i : int)
  : List<string> =
  let live = liveBranches client
  match rng.Next 4 with
  | 0 ->
    execAt
      client
      "INSERT INTO branches (id, name, parent_id) VALUES ($id, $n, $p)"
      [ "$id", box (string (System.Guid.NewGuid()))
        "$n", box $"b{i}"
        "$p", box mainId ]
    []
  | _ when List.isEmpty live -> []
  | 1 ->
    let b = PT.BranchId.Parse live[rng.Next live.Length] |> Option.get
    inTx client (fun ctx ->
      LibDB.ScmActions.foldOn ctx.conn b PT.BranchId.Main $"b{i}" [])
    |> ignore<Option<string> * List<LibDB.ScmDetect.Conflict>>
    []
  | _ ->
    let b = PT.BranchId.Parse live[rng.Next live.Length] |> Option.get
    authorOn client b (fnOps names[rng.Next names.Length] (int64 (i * 7)))

/// What a client can do to a name, beyond adding a fn: deprecate it, document it, remove it, or
/// move it to another name. Nothing when the name isn't bound there.
let private nameOps
  (rng : System.Random)
  (client : string)
  (names : List<string>)
  (i : int)
  : List<PT.PackageOp> =
  let name = names[rng.Next names.Length]
  match fnAt client name with
  | None -> []
  | Some h ->
    let target = PT.Reference.PackageFn(PT.Hash h)
    match rng.Next 5 with
    | 4 -> onTopOf h (fnOps name (int64 (i * 13)))
    | 0 ->
      [ PT.PackageOp.Deprecate(
          fnLoc name,
          Some(PT.Hash h),
          PT.DeprecationKind.Deprecated,
          $"old {i}",
          None
        ) ]
    | 1 ->
      [ PT.PackageOp.UpdateDoc(
          fnLoc name,
          PT.DocPart.WholeItem,
          $"doc {i}",
          None,
          None
        ) ]
    | 2 -> [ PT.PackageOp.Unbind(fnLoc name, Some(PT.Hash h)) ]
    | _ ->
      let other = names[rng.Next names.Length]
      if other = name then
        []
      else
        [ PT.PackageOp.SetName(loc other, target, None)
          PT.PackageOp.Unbind(fnLoc name, Some(PT.Hash h)) ]

/// Random work on two clients of one hub, every message at risk of being lost, applied twice or
/// sent again much later. Once the faults stop and everyone syncs, all three stores hold the same
/// ops and the same names, and no op that was never discarded is missing anywhere.
///
/// <param people>: the clients are two people, so each one's drafts stay off the other's store
/// until committed; and names are also deprecated, documented, removed and moved.
/// <param branches>: branches are also made, worked on and merged, each on any store.
let private converges
  (seeds : List<int>)
  (steps : int)
  (people : bool)
  (branches : bool)
  : unit =
  let waits =
    seeds
    |> List.sumBy (fun seed ->
      withStores 3 (fun stores ->
        let rng = System.Random seed
        let hub, clients = stores[0], [ stores[1]; stores[2] ]
        let skip =
          clients
          |> List.map (fun c ->
            c,
            if people then
              clients |> List.filter (fun o -> o <> c) |> List.map idOf
            else
              [])
          |> Map.ofList
        let start =
          { hub = hub
            clients = clients
            received = clients |> List.map (fun c -> c, S.cursor c) |> Map.ofList
            acked = clients |> List.map (fun c -> c, S.cursor hub) |> Map.ofList
            sent = []
            skip = skip
            waited = 0 }
        let names = [ "n1"; "n2"; "n3"; "n4" ]
        let step
          (w : World, authored : Set<string>, discarded : Set<string>)
          (i : int)
          =
          let client = clients[rng.Next 2]
          if branches && rng.Next 5 = 0 then
            let ids = branchStep rng client names i
            (w, Set.union authored (Set.ofList ids), discarded)
          else if rng.Next 6 = 0 then
            // a fn calling a committed one, and pages that overtake the ones before them
            match
              rng.Next 2, committedFnAt client names[rng.Next names.Length]
            with
            | 0, Some callee ->
              let ids =
                author
                  client
                  (callerOps names[rng.Next names.Length] callee (int64 i))
              (w, Set.union authored (Set.ofList ids), discarded)
            | _ -> (ahead rng w client, authored, discarded)
          else
            match rng.Next(if people then 14 else 12) with
            | 0
            | 1
            | 2 ->
              let ids =
                author
                  client
                  (fnOps names[rng.Next names.Length] (int64 (seed * 1000 + i)))
              (w, Set.union authored (Set.ofList ids), discarded)
            | 3 ->
              // the whole draft, or some of what it says about names, as a discard of a name does:
              // a definition only goes with everything else
              let some =
                if rng.Next 4 = 0 then
                  mainDraft client
                else
                  mainDraftNaming client |> List.filter (fun _ -> rng.Next 3 = 0)
              discard client some
              (w, authored, Set.union discarded (Set.ofList some))
            | 4 ->
              // the whole draft, or one name's change with the definitions, as settling a
              // conflict commits what it wrote
              let naming = mainDraftNaming client
              if naming.Length = 1 && rng.Next 2 = 0 then
                let defining = mainDraft client |> List.except naming
                let some = naming @ defining
                commitOnlyAs
                  client
                  (System.Guid.NewGuid().ToString("N"))
                  $"settle {i}"
                  (Some some)
              else
                commit client $"c{i}"
              (w, authored, discarded)
            | 5
            | 6 -> (push rng (faultOf rng) w client, authored, discarded)
            | 7
            | 8 -> (pull rng (faultOf rng) w client, authored, discarded)
            | 10 ->
              trimAll w
              (w, authored, discarded)
            | 11 when rng.Next 4 = 0 -> (rejoin w client, authored, discarded)
            | 12
            | 13 ->
              let ids = author client (nameOps rng client names i)
              (w, Set.union authored (Set.ofList ids), discarded)
            | _ ->
              if not (List.isEmpty w.sent) then
                let (target, old) = w.sent[rng.Next(List.length w.sent)]
                applyAt target old |> ignore<S.Applied>
              (w, authored, discarded)
        let (w, authored, discarded) =
          [ 1..steps ] |> List.fold step (start, Set.empty, Set.empty)
        let w = settle w 10
        // Two people's drafts meet only once committed.
        let w =
          if people then
            for c in clients do
              commit c "the rest"
            settle w 10
          else
            w
        let all = hub :: clients
        let ops = all |> List.map opsOf
        let names = all |> List.map namesOf
        let same (i : int) =
          Expect.equal
            (Set.difference ops[i] ops[0], Set.difference ops[0] ops[i])
            (Set.empty, Set.empty)
            $"seed {seed}: client {i} holds the hub's ops (only there, only on the hub)"
        same 1
        same 2
        Expect.equal
          names[1]
          names[0]
          $"seed {seed}: client 1 binds the hub's names"
        Expect.equal
          names[2]
          names[0]
          $"seed {seed}: client 2 binds the hub's names"
        if branches then
          let made = all |> List.map branchesOf
          Expect.equal
            made[1]
            made[0]
            $"seed {seed}: client 1 has the hub's branches, merged alike"
          Expect.equal
            made[2]
            made[0]
            $"seed {seed}: client 2 has the hub's branches, merged alike"
          Expect.isNonEmpty made[0] $"seed {seed}: some branch was made"
        if people then
          let notes = all |> List.map notesOf
          Expect.equal
            notes[1]
            notes[0]
            $"seed {seed}: client 1 has the hub's deprecations and docs"
          Expect.equal
            notes[2]
            notes[0]
            $"seed {seed}: client 2 has the hub's deprecations and docs"
        let held = ops[0] |> Set.map (fun (id, _, _) -> id)
        let lost = Set.difference (Set.difference authored discarded) held
        Expect.isEmpty lost $"seed {seed}: no op that was never discarded is gone"
        let unnamed =
          rowsAt hub "SELECT id FROM package_ops WHERE person = ''" [] (fun r ->
            r.GetString 0)
          |> Set.ofList
          |> Set.intersect authored
        Expect.isEmpty
          unnamed
          $"seed {seed}: every op the hub took names its person"
        for store in all do
          Expect.equal
            (waitingAt store)
            0L
            $"seed {seed}: nothing still waits once all arrived"
        w.waited))
  Expect.isGreaterThan
    waits
    0
    "something arrived before what it needs, at least once"

let convergesWhateverTheNetworkDoes =
  testCase
    "random work and a faulty network: every store ends up the same, nothing lost"
  <| fun () -> converges [ 1..5 ] 80 false false

let twoPeopleConvergeWhateverTheNetworkDoes =
  testCase
    "two people renaming, removing, deprecating and documenting over a faulty network converge"
  <| fun () -> converges [ 1..5 ] 80 true false

let branchesConvergeWhateverTheNetworkDoes =
  testCase
    "branches made, worked on and merged on any store over a faulty network converge"
  <| fun () -> converges [ 1..8 ] 120 false true


let tests =
  testSequenced
  <| testList
    "SyncStore"
    [ whatArrivesAppliesOnce
      aDiscardTravels
      aCommitOutlivesADiscardElsewhere
      draftsStayWithTheirOwner
      firstContactSendsWhatIsMissing
      pagesAddUpToTheWhole
      trimKeepsTheLatestEntry
      aBlobAddedAfterASweepTravels
      aBlobFromFirstContactTravelsOn
      oneOpCommittedOnTwoStoresEndsInOneCommit
      anOlderRemovalArrivingLateKeepsTheNewer
      anOlderEditThatArrivesLateShowsWhenTheNewerGoes
      aNameWaitsForItsFn
      aCallerWaitsForItsCallee
      aChangeMadeAfterAReadGoesNext
      namesOfOneFnTravelOnTheirOwn
      anEditAfterAFastPeersStillWins
      aSkewedPeersWinIsSeen
      anEditBeatsAnotherStoresLaterFollowedCopy
      anEditAndARemovalItNeverSawAgree
      convergesWhateverTheNetworkDoes
      twoPeopleConvergeWhateverTheNetworkDoes
      branchesConvergeWhateverTheNetworkDoes ]
