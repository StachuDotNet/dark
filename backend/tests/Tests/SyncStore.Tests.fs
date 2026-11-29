/// The sync store calls (`LibDB.SyncStore`) between two private copies of the test store. The
/// exchange around them is Dark, and tested there (`packages/darklang/tests/cli/sync.dark`).
module Tests.SyncStore

open System.Threading.Tasks
open Expecto
open Fumble
open LibDB.Sqlite
open TestUtils.TestUtils

module PT = LibExecution.ProgramTypes
module S = LibDB.SyncStore

// Switching LibDB's store is process-wide, so these tests run sequentially.
let private withStores (count : int) (run : List<unit -> unit> -> Task<unit>) =
  task {
    let directory = System.IO.Directory.CreateTempSubdirectory("sync-store-")
    let original = LibDB.Sqlite.currentDbPath
    let paths =
      [ 1..count ]
      |> List.map (fun i -> System.IO.Path.Combine(directory.FullName, $"{i}.db"))
    for path in paths do
      match LibDB.Sqlite.Backup.toTestBaseline path with
      | Error error -> failtest $"{error}"
      | Ok() -> ()
    let using (path : string) () =
      Sql.useStoreForTesting path
      LibDB.Caching.invalidateAll ()
    try
      do! run (paths |> List.map using)
    finally
      using original ()
      try
        directory.Delete true
      with _ ->
        ()
  }

let private loc (name : string) : PT.PackageLocation =
  { owner = "Tests"; modules = [ "Synced" ]; name = name }

let private source (body : string) = $"module Tests.Synced\n{body}"

let private since (c : S.Cursor) = S.changesSince c "elsewhere" [] 10000L

let private applied (changes : S.Changes) : S.Applied =
  match S.apply changes [] S.Again with
  | Ok a -> a
  | Error e -> failtest $"apply failed: {e}"

let private mainDraft () : List<string> =
  Sql.query
    "SELECT id FROM package_ops
     WHERE commit_hash IS NULL AND branch_id = '00000000-0000-0000-0000-000000000001'"
  |> Sql.executeRows (fun read -> read.string "id")


let whatArrivesAppliesOnce =
  testTask "what one store sends applies to another once" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          a ()
          let start = S.cursor ()
          let! _ = authorIntoMain (source "let once(): Int64 = 73019284")
          let changes = since start
          b ()
          let first = applied changes
          let again = applied changes
          Expect.equal first.ops 2L "the fn and its name"
          Expect.isSome (pmPT.findFn (loc "once")) "the name resolves there"
          Expect.equal again.ops 0L "the second time takes no op"
          Expect.equal again.entries 0L "and no journal entry"
        })
  }

let aDiscardTravels =
  testTask "a discarded draft is removed from the other store" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          a ()
          let before = Set.ofList (mainDraft ())
          let start = S.cursor ()
          let! _ = authorIntoMain (source "let gone(): Int64 = 73019285")
          let first = since start
          let added = Set.difference (Set.ofList (mainDraft ())) before
          let _ =
            LibDB.ScmActions.discard
              PT.BranchId.Main
              (LibDB.ScmActions.Ops(Set.toList added))
          let second = since first.upTo
          b ()
          let _ = applied first
          Expect.isSome (pmPT.findFn (loc "gone")) "it arrived"
          let after = applied second
          Expect.equal after.dropped 2L "both ops went"
          LibDB.Caching.invalidateAll ()
          Expect.isNone (pmPT.findFn (loc "gone")) "and the name with them"
          let again = applied second
          Expect.equal again.dropped 0L "a removal applies once"
        })
  }

let aCommitOutlivesADiscardElsewhere =
  testTask
    "a draft committed on one store and discarded on another stays committed on both" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          a ()
          let before = Set.ofList (mainDraft ())
          let start = S.cursor ()
          let! _ = authorIntoMain (source "let both(): Int64 = 73019294")
          let first = since start
          let added = Set.difference (Set.ofList (mainDraft ())) before
          b ()
          let bStart = S.cursor ()
          let _ = applied first
          let _ =
            LibDB.ScmActions.commit
              PT.BranchId.Main
              "keep"
              LibDB.ScmActions.Whole
              false
          let fromB = since bStart
          a ()
          let _ =
            LibDB.ScmActions.discard
              PT.BranchId.Main
              (LibDB.ScmActions.Ops(Set.toList added))
          let fromA = since first.upTo
          let _ = applied fromB
          b ()
          let _ = applied fromA
          let committed () =
            Sql.query
              "SELECT COUNT(*) AS n FROM package_ops
               WHERE id IN (SELECT value FROM json_each(@ids)) AND commit_hash IS NOT NULL"
            |> Sql.parameters
              [ "ids", Sql.string (LibDB.Sqlite.jsonStrings (Set.toList added)) ]
            |> Sql.executeRow (fun read -> read.int64 "n")
          Expect.equal (committed ()) 2L "b keeps the committed op"
          a ()
          Expect.equal (committed ()) 2L "a takes the commit back"
        })
  }

let aMergeMovesOpsThereToo =
  testTask "a merge moves the branch's ops to main in the other store" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          a ()
          let start = S.cursor ()
          let branch = (LibDB.ScmActions.start "sync-merge" PT.BranchId.Main).id
          let! ops = parsePackageOps (source "let merged(): Int64 = 73019286")
          let _ = LibDB.Inserts.authorOn branch "op" ops
          let first = since start
          match LibDB.ScmActions.merge branch [] (fun _ -> ()) (fun () -> ()) with
          | Ok _ -> ()
          | Error e -> failtest $"the merge failed: {e}"
          let second = since first.upTo
          b ()
          let _ = applied first
          let onBranch () =
            Sql.query "SELECT COUNT(*) AS n FROM package_ops WHERE branch_id = @b"
            |> Sql.parameters [ "b", Sql.string (string branch) ]
            |> Sql.executeRow (fun read -> read.int64 "n")
          Expect.equal (onBranch ()) 2L "the branch's ops arrived on the branch"
          let _ = applied second
          Expect.equal (onBranch ()) 0L "the merge took them off it"
          LibDB.Caching.invalidateAll ()
          Expect.isSome (pmPT.findFn (loc "merged")) "and main binds the name"
        })
  }

let draftsStayWithTheirOwner =
  testTask "a draft that came from another person's store stays where it is" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, hub = stores[0], stores[1]
          a ()
          let fromA = (S.changesSince (S.cursor ()) "x" [] 1L).from
          let start = S.cursor ()
          let! _ = authorIntoMain (source "let draft(): Int64 = 73019287")
          let first = since start
          let _ =
            LibDB.ScmActions.commit
              PT.BranchId.Main
              "sync"
              LibDB.ScmActions.Whole
              false
          let second = since first.upTo
          hub ()
          let hubStart = S.cursor ()
          let _ = applied first
          let hidden = S.changesSince hubStart "someone" [ fromA ] 10000L
          let shown = S.changesSince hubStart "someone" [] 10000L
          Expect.isEmpty hidden.ops "another person gets none of the draft"
          Expect.equal
            (List.length shown.ops)
            2
            "the owner's other stores get all of it"
          let _ = applied second
          let committed = S.changesSince hubStart "someone" [ fromA ] 10000L
          let ids (c : S.Changes) = c.ops |> List.map (fun o -> o.id) |> Set.ofList
          Expect.isTrue
            (Set.isSubset (ids first) (ids committed))
            "committed, it goes to everyone"
        })
  }

let firstContactSendsWhatIsMissing =
  testTask "first contact sends only what the other store lacks" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          b ()
          let have = S.holdings ()
          a ()
          Expect.isEmpty
            (S.changesFor (S.holdings ()) []).ops
            "nothing for a store's own copy"
          let! _ = authorIntoMain (source "let fresh(): Int64 = 73019288")
          let changes = S.changesFor have []
          Expect.equal (List.length changes.ops) 2 "just the new fn and its name"
          b ()
          Expect.equal
            (match S.apply changes [] S.First with
             | Ok a -> a.ops
             | Error _ -> -1L)
            2L
            "and they apply"
        })
  }

/// Everything after <param c>, one journal entry a page.
let rec private pages (c : S.Cursor) (acc : List<S.Changes>) : List<S.Changes> =
  let page = S.changesSince c "elsewhere" [] 1L
  if page.more then pages page.upTo (page :: acc) else List.rev (page :: acc)

let pagesAddUpToTheWhole =
  testTask "changes taken a page at a time add up to the whole" {
    do!
      withStores 2 (fun stores ->
        task {
          let a, b = stores[0], stores[1]
          a ()
          let start = S.cursor ()
          let! _ =
            authorIntoMain (
              source
                "let p1(): Int64 = 73019291\nlet p2(): Int64 = 73019292\nlet p3(): Int64 = 73019293"
            )
          let all = pages start []
          Expect.isGreaterThan (List.length all) 3 "one entry a page"
          b ()
          let took = all |> List.sumBy (fun page -> (applied page).ops)
          Expect.equal took 6L "every op, once"
          for name in [ "p1"; "p2"; "p3" ] do
            Expect.isSome (pmPT.findFn (loc name)) $"{name} resolves"
        })
  }

let trimKeepsTheLatestEntry =
  testTask "a trim drops replaced journal entries and keeps the latest of each row" {
    do!
      withStores 1 (fun stores ->
        task {
          stores[0]()
          let! _ = authorIntoMain (source "let trimmed(): Int64 = 73019289")
          let! _ = authorIntoMain (source "let trimmed(): Int64 = 73019290")
          let _ =
            LibDB.ScmActions.commit
              PT.BranchId.Main
              "trim"
              LibDB.ScmActions.Whole
              false
          let replaced () =
            Sql.query
              "SELECT COUNT(*) AS n FROM sync_journal j
               WHERE EXISTS (SELECT 1 FROM sync_journal k WHERE k.key = j.key AND k.seq > j.seq)"
            |> Sql.executeRow (fun read -> read.int64 "n")
          let rows () =
            Sql.query "SELECT COUNT(DISTINCT key) AS n FROM sync_journal"
            |> Sql.executeRow (fun read -> read.int64 "n")
          let before = rows ()
          Expect.isGreaterThan
            (replaced ())
            0L
            "the commit replaced the draft's entries"
          let dropped = S.trim (S.cursor ()).journal
          Expect.isGreaterThan dropped 0L "some went"
          Expect.equal (replaced ()) 0L "every replaced entry went"
          Expect.equal (rows ()) before "every row still has its latest"
        })
  }


let tests =
  testSequenced
  <| testList
    "SyncStore"
    [ whatArrivesAppliesOnce
      aDiscardTravels
      aCommitOutlivesADiscardElsewhere
      aMergeMovesOpsThereToo
      draftsStayWithTheirOwner
      firstContactSendsWhatIsMissing
      pagesAddUpToTheWhole
      trimKeepsTheLatestEntry ]
