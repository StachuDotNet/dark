/// The store's mirror (`LibDB.StoreMirror`): what the writer appends says what SQLite holds, a
/// rebuild says the same, and a mirror that is behind, missing or torn is put right.
module Tests.StoreMirror

open Expecto

open System.IO
open Microsoft.Data.Sqlite

open Prelude

module PT = LibExecution.ProgramTypes
module BS = LibSerialization.Binary.Serialization
module Mirror = LibDB.StoreMirror
module CliInstance = Tests.CliInstance


// -- reading a mirror ---------------------------------------------------------------------

let private u32 (b : byte[]) (at : int) : int =
  int (System.BitConverter.ToUInt32(b, at))

let private hex (b : byte[]) : string =
  System.Convert.ToHexString(b).ToLowerInvariant()

/// Each good record's lines, each op line with its blob, from the first record to the first that
/// is torn or does not chain.
let private read (dir : string) : List<List<string * Option<byte[]>>> =
  let log = File.ReadAllBytes(Path.Combine(dir, "log"))
  let pack = File.ReadAllBytes(Path.Combine(dir, "pack"))
  let rec go (at : int) (previous : byte[]) acc =
    let length = if log.Length - at < 16 then -1 else u32 log at
    if length < 4 || length > log.Length - at - 12 then
      List.rev acc
    else
      let body = Array.sub log (at + 12) length
      let check =
        System.Security.Cryptography.SHA256.HashData(Array.append previous body)
        |> Array.take 8
      if check <> Array.sub log (at + 4) 8 then
        List.rev acc
      else
        let headerLength = u32 body 0
        let data = at + 16 + headerLength
        let lines =
          System.Text.Encoding.UTF8.GetString(body, 4, headerLength).Split('\n')
          |> List.ofArray
          |> List.map (fun l ->
            let fields = l.Split('\t')
            let where =
              if fields[0] = "op" && fields.Length = 12 then Some fields[10]
              elif fields[0] = "blob" && fields.Length = 3 then Some fields[2]
              else None
            match where with
            | Some where ->
              match where.Split(':') with
              | [| "pack"; o; n |] -> (l, Some(Array.sub pack (int o) (int n)))
              | [| "rec"; o; n |] -> (l, Some(Array.sub log (data + int o) (int n)))
              | _ -> (l, None)
            | None -> (l, None))
        go (at + 12 + length) check (lines :: acc)
  go 0 (Array.zeroCreate 8) []

/// What a store's truth comes to: each op row (draft flag, stamp, blob; then commit, created,
/// branch written on, source), and every other truth row, by its key.
type private State =
  { ops : Map<string, string>
    meta : Map<string, string>
    rows : Map<string, string> }

let private tab (fields : List<string>) : string = String.concat "\t" fields

/// A mirror's lines folded into the state they say.
let private fold (records : List<List<string * Option<byte[]>>>) : State =
  let empty = { ops = Map.empty; meta = Map.empty; rows = Map.empty }
  let each (ids : string) (f : State -> string -> State) (s : State) =
    ids.Split(',') |> Array.fold f s
  records
  |> List.concat
  |> List.fold
    (fun s (l, blob) ->
      match l.Split('\t') |> List.ofArray with
      | "op" :: id :: branch :: draft :: ts :: _ ->
        let b = blob |> Option.map hex |> Option.defaultValue ""
        { s with ops = Map.add (tab [ branch; id ]) (tab [ draft; ts; b ]) s.ops }
      | [ "opmeta"; branch; id; commit; created; authoredOn; source; _author; seed ] ->
        { s with
            meta =
              Map.add
                (tab [ branch; id ])
                (tab [ commit; created; authoredOn; source; seed ])
                s.meta }
      | [ "blob"; hash; _ ] ->
        let b = blob |> Option.map hex |> Option.defaultValue ""
        { s with rows = Map.add ("blob\t" + hash) b s.rows }
      | [ "blob-drop"; hash ] ->
        { s with rows = Map.remove ("blob\t" + hash) s.rows }
      | [ "commit"; branch; _; ids ] ->
        each
          ids
          (fun s id ->
            let key = tab [ branch; id ]
            match Map.tryFind key s.ops with
            | Some op -> { s with ops = Map.add key ("0" + op.Substring 1) s.ops }
            | None -> s)
          s
      | [ "drop"; branch; ids ] ->
        each
          ids
          (fun s id ->
            let key = tab [ branch; id ]
            { s with ops = Map.remove key s.ops; meta = Map.remove key s.meta })
          s
      | [ "move"; from; into; ids ] ->
        each
          ids
          (fun s id ->
            let key = tab [ from; id ]
            match Map.tryFind key s.ops with
            | Some op ->
              { s with
                  ops = s.ops |> Map.remove key |> Map.add (tab [ into; id ]) op
                  meta = Map.remove key s.meta }
            | None -> s)
          s
      | [ "branch"; id; parent; name; created; _owner ] ->
        { s with
            rows =
              Map.add
                ("branch\t" + id)
                (tab [ parent; name; created; ""; "" ])
                s.rows }
      | [ "branch-state"; id; merged; archived ] ->
        match Map.tryFind ("branch\t" + id) s.rows with
        | Some row ->
          let kept = row.Split('\t') |> Array.take 3 |> List.ofArray
          { s with
              rows =
                Map.add ("branch\t" + id) (tab (kept @ [ merged; archived ])) s.rows }
        | None -> s
      | "commit-row" :: hash :: rest ->
        { s with rows = Map.add ("commit\t" + hash) (tab rest) s.rows }
      | "conflict" :: id :: rest ->
        { s with rows = Map.add ("conflict\t" + id) (tab rest) s.rows }
      | [ "base"; branch; location; hash ] ->
        { s with rows = Map.add (tab [ "base"; branch; location ]) hash s.rows }
      | [ "branch-drop"; id ] ->
        { s with rows = Map.remove ("branch\t" + id) s.rows }
      | [ "commit-row-drop"; hash ] ->
        { s with rows = Map.remove ("commit\t" + hash) s.rows }
      | [ "conflict-drop"; id ] ->
        { s with rows = Map.remove ("conflict\t" + id) s.rows }
      | [ "base-drop"; branch; location ] ->
        { s with rows = Map.remove (tab [ "base"; branch; location ]) s.rows }
      | _ -> s)
    empty

/// The same state, read from the SQLite file itself.
let private truth (dbPath : string) : State =
  use conn = new SqliteConnection($"Data Source={dbPath};Pooling=False")
  conn.Open()
  let rows (sql : string) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    use r = cmd.ExecuteReader()
    [ while r.Read() do
        List.init r.FieldCount (fun i ->
          if r.IsDBNull i then
            ""
          else
            match r.GetValue i with
            | :? (byte[]) as b -> hex b
            | v -> string v) ]
  let text (s : string) = hex (System.Text.Encoding.UTF8.GetBytes s)
  let opRows =
    rows
      "SELECT branch_id, id, commit_hash IS NULL, origin_ts, op_blob, coalesce(commit_hash, ''),
              created_at, authored_on, source,
              EXISTS (SELECT 1 FROM seed_ops s WHERE s.op_id = package_ops.id) FROM package_ops"
  { ops =
      opRows
      |> List.map (fun r ->
        match r with
        | [ branch; id; draft; ts; blob; _; _; _; _; _ ] ->
          (tab [ branch; id ], tab [ draft; ts; blob ])
        | _ -> ("", ""))
      |> Map.ofList
    meta =
      opRows
      |> List.map (fun r ->
        match r with
        | [ branch; id; _; _; _; commit; created; authoredOn; source; seed ] ->
          (tab [ branch; id ], tab [ commit; created; authoredOn; source; seed ])
        | _ -> ("", ""))
      |> Map.ofList
    rows =
      [ for r in
          rows
            "SELECT id, parent_id, name, created_at, merged_at, archived_at FROM branches" do
          ("branch\t" + r[0], tab r[1..])
        for r in
          rows
            "SELECT hash, branch_id, message, origin_ts, created_at, parent, housekeeping FROM commits" do
          ("commit\t" + r[0], tab ([ r[1]; text r[2] ] @ r[3..]))
        for r in
          rows
            "SELECT id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to,
                    reason, status, resolved_by, origin_ts, created_at, branch_id FROM conflicts" do
          ("conflict\t" + text r[0], tab (List.map text r[1..]))
        for r in rows "SELECT hash, bytes FROM package_blobs" do
          ("blob\t" + r[0], r[1])
        for r in
          rows
            "SELECT branch_id, owner, modules, name, base_hash FROM branch_name_bases" do
          let location =
            String.concat
              "."
              ([ r[1] ] @ (if r[2] = "" then [] else [ r[2] ]) @ [ r[3] ])
          (tab [ "base"; r[0]; location ], r[4]) ]
      |> Map.ofList }

/// <param store>'s mirror, folded, is what its SQLite file holds, and its last record says where
/// the store stands.
let expectMirrorsTruth (store : Store) (what : string) : unit =
  let records = read (Mirror.dirOf store.path)
  let folded = fold records
  let expected = truth store.path
  Expect.equal
    folded.rows
    expected.rows
    $"{what}: branches, commits, conflicts and bases"
  Expect.equal
    folded.meta
    expected.meta
    $"{what}: each op's commit, stamps and source"
  Expect.equal folded.ops expected.ops $"{what}: the op log"
  let last =
    records |> List.last |> Option.defaultValue [] |> List.map fst |> List.last
  Expect.isTrue
    (last |> Option.exists (fun l -> l.StartsWith "at\t"))
    $"{what}: the last record says where the store stands"


// -- a store of its own -------------------------------------------------------------------

/// A store holding only the truth tables, in a fresh HOME, with its mirror made.
let private freshStore () : Store =
  let home =
    Path.Combine(Path.GetTempPath(), $"store-mirror-{System.Guid.NewGuid()}")
  let store = Store.at home
  Directory.CreateDirectory store.runDir |> ignore<DirectoryInfo>
  let schema =
    LibDB.Sqlite.Sql.query
      TestUtils.TestUtils.store
      "SELECT sql FROM sqlite_master WHERE type = 'table' AND name IN
         ('package_ops', 'commits', 'branches', 'branch_name_bases', 'conflicts',
          'seed_ops', 'package_blobs', 'review_verdicts')"
    |> LibDB.Sqlite.Sql.executeRows (fun read -> read.string "sql")
  use conn = LibDB.Sqlite.connect store
  for sql in schema do
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteNonQuery() |> ignore<int>
  LibDB.Sqlite.Sql.ensureMirror store
  store

let private dispose (store : Store) : unit =
  try
    Directory.Delete(store.home, true)
  with _ ->
    ()

/// <param statements> in one write transaction, as the store's own writers make them.
let private write
  (store : Store)
  (statements : List<string * List<string * obj>>)
  : unit =
  use conn = LibDB.Sqlite.connect store
  use tx = new LibDB.Sqlite.Transaction(conn)
  for (sql, ps) in statements do
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    for (name, value) in ps do
      cmd.Parameters.AddWithValue(name, value) |> ignore<SqliteParameter>
    cmd.ExecuteNonQuery() |> ignore<int>
  tx.Commit()

/// A write that does not go through `Sqlite.Transaction`, as a build without the mirror makes it.
let private writeAround (store : Store) (sql : string) : unit =
  use conn = new SqliteConnection($"Data Source={store.path};Pooling=False")
  conn.Open()
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  cmd.ExecuteNonQuery() |> ignore<int>


// -- the scenario -------------------------------------------------------------------------

let private main = string PT.BranchId.Main
let private feature = "00000000-0000-0000-0000-0000000000f1"

let private at (name : string) : PT.ItemLocation =
  { owner = "Tests"; modules = [ "Mirror" ]; name = name }

let private shape = PT.Hash(String.replicate 64 "1")
let private five = PT.Hash(String.replicate 64 "2")
let private seven = PT.Hash(String.replicate 64 "3")

let private addShape =
  PT.PackageOp.AddType
    { hash = shape
      declaration =
        { typeParams = []
          bounds = []
          definition = PT.TypeDeclaration.Alias PT.TInt64 }
      description = "A shape.\nOn two lines." }

let private addFive =
  PT.PackageOp.AddValue
    { hash = five
      description = ""
      typ =
        Some(
          PT.TCustomType(
            { originalName = [ "Shape" ]
              resolved =
                Ok
                  { name = PT.FQTypeName.Package shape; location = Some(at "Shape") } },
            []
          )
        )
      body = PT.EInt64(1UL, 5L) }

let private addSeven =
  PT.PackageOp.AddFn
    { hash = seven
      body = PT.EInt64(2UL, 7L)
      typeParams = []
      parameters = NEList.singleton { name = "x"; typ = PT.TInt64; description = "" }
      returnType = PT.TInt64
      description = "seven"
      bounds = [] }

let private deprecateSeven =
  PT.PackageOp.Deprecate(
    PT.PackageLocation.Fn(at "seven"),
    Some seven,
    PT.DeprecationKind.Deprecated,
    "use five",
    None
  )

let private docSeven =
  PT.PackageOp.UpdateDoc(
    PT.PackageLocation.Fn(at "seven"),
    PT.DocPart.Parameter 0,
    "the x",
    None,
    None
  )

let private unbindFive =
  PT.PackageOp.Unbind(PT.PackageLocation.Value(at "five"), Some five)

let private insertOps (branch : string) (first : int) (ops : List<PT.PackageOp>) =
  ops
  |> List.mapi (fun i op ->
    let id = LibDB.Inserts.computeOpHash op
    ("INSERT INTO package_ops
        (id, branch_id, authored_on, op_blob, op_kind, origin_ts, created_at, source)
      VALUES (@id, @branch, @branch, @blob, @kind, @ts, @created, 'op')",
     [ "@id", box (string id)
       "@branch", box branch
       "@blob", box (BS.PT.PackageOp.serialize id op)
       "@kind", box (BS.PT.PackageOp.kind op)
       "@ts", box $"2026-12-19T00:00:00.000Z-{first + i:D4}"
       "@created", box $"2026-12-19 00:00:{first + i:D2}.000" ]))

/// Adds of three kinds and their names, a commit, a branch with a deprecation, a doc and an
/// unbind, one of them discarded, a conflict, and the branch merged.
let private scenario (store : Store) : unit =
  write
    store
    (("INSERT INTO seed_ops (op_id) VALUES (@id)",
      [ "@id", box (string (LibDB.Inserts.computeOpHash addShape)) ])
     :: insertOps
       main
       1
       [ addShape
         PT.PackageOp.SetName(at "Shape", PT.PackageType shape, None)
         addFive
         PT.PackageOp.SetName(at "five", PT.PackageValue five, None)
         addSeven
         PT.PackageOp.SetName(at "seven", PT.PackageFn seven, None) ])
  write
    store
    [ "INSERT INTO commits (hash, branch_id, message, origin_ts, created_at, parent, housekeeping)
       VALUES ('c1', @main, 'first	with a tab', '2026-12-19T00:00:10.000Z', '2026-12-19 00:00:10', '', 0)",
      [ "@main", box main ]
      "UPDATE package_ops SET commit_hash = 'c1' WHERE branch_id = @main AND commit_hash IS NULL",
      [ "@main", box main ]
      "INSERT INTO package_blobs (hash, length, bytes) VALUES ('b1', 3, x'010203')",
      [] ]
  write
    store
    [ "INSERT INTO branches (id, name, parent_id, created_at)
       VALUES (@feature, 'feature', @main, '2026-12-19 00:00:11')",
      [ "@feature", box feature; "@main", box main ] ]
  write
    store
    (insertOps feature 12 [ deprecateSeven; docSeven; unbindFive ]
     @ [ "INSERT INTO branch_name_bases (branch_id, owner, modules, name, base_hash)
          VALUES (@feature, 'Tests', 'Mirror', 'five', @five)",
         [ "@feature", box feature; "@five", box (string five) ] ])
  write
    store
    [ "DELETE FROM package_ops WHERE branch_id = @feature AND id = @id",
      [ "@feature", box feature
        "@id", box (string (LibDB.Inserts.computeOpHash docSeven)) ] ]
  write
    store
    [ "INSERT INTO conflicts
         (id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to, reason,
          status, origin_ts, created_at, branch_id)
       VALUES ('k1', 'Tests', 'Mirror', 'seven', 'fn', '', 'same-name-different-hash', '[]',
               @seven, 'later-origin-ts', 'pending', '2026-12-19T00:00:16.000Z',
               '2026-12-19 00:00:16', @feature)",
      [ "@seven", box (string seven); "@feature", box feature ] ]
  write
    store
    [ "UPDATE package_ops SET branch_id = @main WHERE branch_id = @feature",
      [ "@main", box main; "@feature", box feature ]
      "UPDATE conflicts SET branch_id = @main WHERE branch_id = @feature",
      [ "@main", box main; "@feature", box feature ]
      "DELETE FROM branch_name_bases WHERE branch_id = @feature",
      [ "@feature", box feature ]
      "UPDATE branches SET merged_at = '2026-12-19 00:00:17' WHERE id = @feature",
      [ "@feature", box feature ] ]

let private fixture = LibConfig.Dirs.testdataDir + "store-mirror/"

let private writesTheFixture =
  test "the scenario's mirror is the fixture, byte for byte" {
    let store = freshStore ()
    try
      scenario store
      let dir = Mirror.dirOf store.path
      let same =
        [ "log"; "pack" ]
        |> List.forall (fun f ->
          File.Exists(fixture + f)
          && File.ReadAllBytes(Path.Combine(dir, f)) = File.ReadAllBytes(
            fixture + f
          ))
      if not same then
        let kept = Path.Combine(Path.GetTempPath(), "store-mirror-actual")
        Directory.CreateDirectory kept |> ignore<DirectoryInfo>
        for f in [ "log"; "pack" ] do
          File.Copy(Path.Combine(dir, f), Path.Combine(kept, f), true)
        failtest
          $"the mirror differs from {fixture}. If the change is meant, copy {kept}/log and pack there"
      expectMirrorsTruth store "the scenario"
    finally
      dispose store
  }

let private rebuildSaysTheSame =
  test "a rebuild from SQLite folds to what the appends did" {
    let store = freshStore ()
    try
      scenario store
      expectMirrorsTruth store "appended"
      let appended = fold (read (Mirror.dirOf store.path))
      Directory.Delete(Mirror.dirOf store.path, true)
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "rebuilt"
      Expect.equal (fold (read (Mirror.dirOf store.path))) appended "the same state"
      Expect.equal
        (read (Mirror.dirOf store.path) |> List.head |> Option.map (List.map fst))
        (Some [ "format\t1" ])
        "a rebuilt mirror starts with its format"
    finally
      dispose store
  }

let private behindIsCaughtUp =
  test "a write the mirror missed is caught up, at start or at the next write" {
    let store = freshStore ()
    try
      scenario store
      writeAround
        store
        "INSERT INTO branches (id, name, parent_id, created_at)
         VALUES ('00000000-0000-0000-0000-0000000000f2', 'missed', '00000000-0000-0000-0000-000000000001',
                 '2026-12-19 00:00:20')"
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "after a start"
      writeAround
        store
        ("UPDATE branches SET name = 'missed again' WHERE id = '" + feature + "'")
      write store [ "DELETE FROM package_ops WHERE seq = 1", [] ]
      expectMirrorsTruth store "after the next write"
      // a crash between a commit and its record: the `pending` file says so
      writeAround store "DELETE FROM package_ops WHERE seq = 2"
      File.WriteAllText(Path.Combine(Mirror.dirOf store.path, "pending"), "")
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "after a crash"
      Expect.isFalse
        (File.Exists(Path.Combine(Mirror.dirOf store.path, "pending")))
        "the rebuild clears it"
    finally
      dispose store
  }

let private missingIsMade =
  test
    "a missing mirror is made at start, and nothing is written for a store without one" {
    let store = freshStore ()
    try
      let dir = Mirror.dirOf store.path
      Directory.Delete(dir, true)
      scenario store
      Expect.isFalse (Directory.Exists dir) "no mirror until a start makes one"
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "made"
      // a reload's purge empties the op log, and the refill that follows is the whole store
      write store [ "DELETE FROM package_ops", [] ]
      Expect.isFalse (Directory.Exists dir) "emptying the op log removes the mirror"
      write store (insertOps main 30 [ addSeven ])
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "made after the refill"
    finally
      dispose store
  }

let private tornTailIsIgnored =
  test "a torn tail is read as not there, and the next write puts the mirror right" {
    let store = freshStore ()
    try
      scenario store
      let dir = Mirror.dirOf store.path
      let log = Path.Combine(dir, "log")
      let whole = read dir |> List.length
      let bytes = File.ReadAllBytes log
      File.WriteAllBytes(
        log,
        Array.append (Array.take (bytes.Length - 5) bytes) [| 1uy; 2uy |]
      )
      Expect.equal
        (read dir |> List.length)
        (whole - 1)
        "the torn record is not read"
      write
        store
        [ "UPDATE branches SET name = 'after' WHERE id = @feature",
          [ "@feature", box feature ] ]
      expectMirrorsTruth store "after a torn tail"
    finally
      dispose store
  }

/// `sync` reads the log while others write it: a read that failed instead of waiting would look like
/// a log with nothing new.
let private readsWaitForTheWriter =
  test "reading the log waits for a record being written" {
    let store = freshStore ()
    try
      let path = Path.Combine(Mirror.dirOf store.path, "log")
      let writer =
        new FileStream(
          path,
          FileMode.Open,
          FileAccess.ReadWrite,
          FileShare.ReadWrite
        )
      let fd = int (writer.SafeFileHandle.DangerousGetHandle())
      Expect.isOk
        (LibExecution.HostPosix.flock fd LibExecution.HostPosix.LOCK_EX)
        "the writer has the log"
      let size =
        System.Threading.Tasks.Task.Run(fun () -> Mirror.fileSize store.path "log")
      let first =
        System.Threading.Tasks.Task.Run(fun () ->
          Mirror.fileRead store.path "log" 0L 4L)
      Expect.isFalse (size.Wait 200) "the size waits"
      Expect.isFalse (first.Wait 200) "the read waits"
      writer.Dispose()
      Expect.equal size.Result (Ok (FileInfo path).Length) "then says the size"
      Expect.equal
        first.Result
        (Ok(Array.take 4 (File.ReadAllBytes path)))
        "and reads the bytes"
    finally
      dispose store
  }

/// Stores written by several processes at once: a writer that couldn't open the log would leave its
/// record out, and the next write would start the log over, and every sync with it.
let private writersWaitForEachOther =
  testTask "writes at once each add a record, and the log goes on" {
    let store = freshStore ()
    try
      scenario store
      let log = Path.Combine(Mirror.dirOf store.path, "log")
      let before = File.ReadAllBytes log
      do!
        [ 1..40 ]
        |> List.map (fun i ->
          System.Threading.Tasks.Task.Run(fun () ->
            write
              store
              [ "UPDATE branches SET name = @name WHERE id = @feature",
                [ "@name", box $"name {i}"; "@feature", box feature ] ]
            Expect.isOk (Mirror.fileSize store.path "log") "the log can be read"))
        |> System.Threading.Tasks.Task.WhenAll
      let after = File.ReadAllBytes log
      Expect.equal
        (Array.take before.Length after)
        before
        "what the log held is still there"
      expectMirrorsTruth store "after writes at once"
    finally
      dispose store
  }

/// The real write paths: authoring, propagation, a commit, a branch, a deprecation, a discard, a
/// merge, an archive.
let private cliWritesAreMirrored =
  testTask "the CLI's writes are mirrored as they happen, and a rebuild agrees" {
    let i = CliInstance.createWithOwnFile ()
    try
      for args in
        [ [ "fn"; "Tests.Mirror.a"; "() : Int64 = 1" ]
          [ "fn"; "Tests.Mirror.b"; "() : Int64 = Tests.Mirror.a() + 1" ]
          [ "commit"; "first"; "-y" ]
          [ "switch"; "-c"; "mirror-work" ]
          [ "fn"; "Tests.Mirror.a"; "() : Int64 = 2" ]
          [ "deprecate"; "fn"; "Tests.Mirror.b"; "-y" ]
          [ "fn"; "Tests.Mirror.c"; "() : Int64 = 3" ]
          [ "discard"; "Tests.Mirror.c"; "-y" ]
          [ "commit"; "work"; "-y" ]
          [ "switch"; "main" ]
          [ "merge"; "mirror-work"; "-y" ]
          [ "branch"; "create"; "spare" ]
          [ "branch"; "archive"; "spare"; "-y" ] ] do
        let! (code, out, err) = CliInstance.runRaw i args
        let command = String.concat " " args
        Expect.equal code 0 $"dark {command}: {out}{err}"
      let store = Store.at (Path.GetDirectoryName i.dir)
      expectMirrorsTruth store "as written"
      Directory.Delete(Mirror.dirOf store.path, true)
      LibDB.Sqlite.Sql.ensureMirror store
      expectMirrorsTruth store "rebuilt"
    finally
      CliInstance.dispose i
  }

let tests =
  testList
    "StoreMirror"
    [ writesTheFixture
      rebuildSaysTheSame
      behindIsCaughtUp
      missingIsMade
      tornTailIsIgnored
      readsWaitForTheWriter
      writersWaitForEachOther
      cliWritesAreMirrored ]
