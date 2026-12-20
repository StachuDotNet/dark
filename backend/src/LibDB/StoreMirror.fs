/// The store's truth (its op log, branches, commits, name bases and conflicts) copied into the Dark
/// store engine's files, in a directory beside the SQLite file. SQLite stays the truth: the copy is
/// derived and local, never synced and never in a seed, and rebuilt from SQLite when it is missing
/// or behind. `Darklang.Store.Log` reads it.
///
/// Two files. `log` holds one record per write transaction; `pack` holds the blobs of the ops that
/// add an item, back to back. A record is length (u32, little-endian) | check (8 bytes) | body. The
/// check is the first 8 bytes of SHA-256 over the previous record's check and this body (zeros
/// before the first), so a record counts only where the one before it does. A body is header length
/// (u32) | header | data: the header is UTF-8 lines of tab-separated fields, the first naming the
/// line's kind, and the data holds the blobs of ops that add no item. Blobs are `package_ops`'
/// `op_blob`, byte for byte.
///
/// Every write transaction goes through `Sqlite.Transaction`, and that is where this hooks in: TEMP
/// triggers note the truth rows a transaction touches, its lines are read from those rows before it
/// commits, and its record is appended after, under a flock on `log`, so records land in commit
/// order. A record ends with an `at` line: where the store stood once it was written (`position`).
/// When the store stands anywhere else when a transaction starts (a build without this wrote it),
/// or a `pending` file says a transaction committed and its record never landed, the mirror is
/// rebuilt instead of appended to. A transaction that
/// empties the op log (a reload's purge) removes the mirror, and the next start makes it again.
module LibDB.StoreMirror

open System
open System.IO
open Microsoft.Data.Sqlite

open Prelude

module PT = LibExecution.ProgramTypes
module BS = LibSerialization.Binary.Serialization
module DE = LibDB.DependencyExtractor

/// The first record of every mirror says it: `format 1`.
let version = 1

/// Where <param dbPath>'s mirror lives: `data.db` -> `data-mirror/`, beside it. Named in
/// `HostSecurity`, which keeps guest file operations out of it as it keeps them out of `data.db`.
let dirOf (dbPath : string) : string = LibExecution.HostSecurity.mirrorDirOf dbPath


let private flock (file : FileStream) (operation : int) : unit =
  match
    LibExecution.HostPosix.flock
      (int (file.SafeFileHandle.DangerousGetHandle()))
      operation
  with
  | Ok() -> ()
  | Error(_, e) ->
    file.Dispose()
    Exception.raiseInternal "could not lock the store mirror" [ "error", e ]

/// One of the mirror's files, open, waiting while a writer has it: .NET takes a lock of its own on
/// every open, and fails rather than wait for another's.
let private openShared (path : string) (mode : FileMode) : FileStream =
  let tryOpen () : Result<FileStream, IOException> =
    try
      Ok(new FileStream(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite))
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> reraise ()
    | :? IOException as e -> Error e
  // the code for a held lock differs per OS, so wait on any
  let deadline = DateTime.UtcNow.AddMinutes 1.0
  let rec go () =
    match tryOpen () with
    | Ok file -> file
    | Error e when DateTime.UtcNow > deadline -> raise e
    | Error _ ->
      Threading.Thread.Sleep 2
      go ()
  go ()

/// One of the mirror's files, open to read, with no writer partway through a record. Closing it
/// unlocks.
let private openToRead (path : string) : FileStream =
  let file = openShared path FileMode.Open
  flock file LibExecution.HostPosix.LOCK_SH
  file

/// The mirror's own files, as `storeFileSize` and `storeFileRead` read them.
let private fileIn (dbPath : string) (file : string) : Result<string, string> =
  if file = "log" || file = "pack" then
    Ok(Path.Combine(dirOf dbPath, file))
  else
    Error $"the store has no file {file}"

let fileSize (dbPath : string) (file : string) : Result<int64, string> =
  fileIn dbPath file
  |> Result.bind (fun path ->
    try
      use f = openToRead path
      Ok f.Length
    with e ->
      Error $"cannot read the store's {file}: {e.Message}")

let fileRead
  (dbPath : string)
  (file : string)
  (offset : int64)
  (length : int64)
  : Result<byte[], string> =
  fileIn dbPath file
  |> Result.bind (fun path ->
    try
      use f = openToRead path
      if offset < 0L || length < 0L || offset + length > f.Length then
        Error $"the store's {file} ends before {offset + length}"
      else
        let bytes = Array.zeroCreate<byte> (int length)
        f.Position <- offset
        f.ReadExactly(bytes, 0, bytes.Length)
        Ok bytes
    with e ->
      Error $"cannot read the store's {file}: {e.Message}")


// -- SQL --------------------------------------------------------------------------------

let private exec (conn : SqliteConnection) (sql : string) : unit =
  Telemetry.count "sql.mirror"
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  cmd.ExecuteNonQuery() |> ignore<int>

let private rows
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * string>)
  (read : SqliteDataReader -> 'a)
  : List<'a> =
  Telemetry.count "sql.mirror"
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (name, value) in ps do
    cmd.Parameters.AddWithValue(name, value) |> ignore<SqliteParameter>
  use reader = cmd.ExecuteReader()
  [ while reader.Read() do
      read reader ]

let private text (r : SqliteDataReader) (i : int) : string =
  if r.IsDBNull i then "" else string (r.GetValue i)

let private texts (r : SqliteDataReader) : List<string> =
  List.init r.FieldCount (text r)

let private line (fields : List<string>) : string = String.concat "\t" fields

let private hex (s : string) : string =
  Convert.ToHexString(Text.Encoding.UTF8.GetBytes s).ToLowerInvariant()


/// The triggers that note what a transaction changes, in this connection's TEMP schema: an op
/// added, moved or committed, or removed, and the key of any other truth row written.
let private triggers : string =
  let state (table : string) (key : List<string>) =
    [ "INSERT", "NEW"; "UPDATE", "NEW"; "DELETE", "OLD" ]
    |> List.map (fun (event, row) ->
      let columns =
        [ "a"; "b"; "c"; "d" ] |> List.take key.Length |> String.concat ", "
      let values = key |> List.map (fun k -> row + "." + k) |> String.concat ", "
      let name = event.ToLowerInvariant()
      $"CREATE TEMP TRIGGER IF NOT EXISTS mirror_{table}_{name}
         AFTER {event} ON main.{table}
         BEGIN INSERT INTO mirror_changes (what, {columns})
           VALUES ('{table}', {values}); END;")
  [ "CREATE TEMP TABLE IF NOT EXISTS mirror_changes
       (n INTEGER PRIMARY KEY, what TEXT NOT NULL, a TEXT, b TEXT, c TEXT, d TEXT);"
    "CREATE TEMP TRIGGER IF NOT EXISTS mirror_op_insert AFTER INSERT ON main.package_ops
       BEGIN INSERT INTO mirror_changes (what, a) VALUES ('op', NEW.seq); END;"
    "CREATE TEMP TRIGGER IF NOT EXISTS mirror_op_update
       AFTER UPDATE OF branch_id, commit_hash ON main.package_ops
       BEGIN INSERT INTO mirror_changes (what, a, b, c)
         VALUES ('op-update', NEW.seq, OLD.branch_id, OLD.commit_hash); END;"
    "CREATE TEMP TRIGGER IF NOT EXISTS mirror_op_delete AFTER DELETE ON main.package_ops
       BEGIN INSERT INTO mirror_changes (what, a, b, c)
         VALUES ('op-delete', OLD.seq, OLD.branch_id, OLD.id); END;" ]
  @ [ "CREATE TEMP TRIGGER IF NOT EXISTS mirror_blob_insert AFTER INSERT ON main.package_blobs
         BEGIN INSERT INTO mirror_changes (what, a) VALUES ('blob', NEW.hash); END;"
      "CREATE TEMP TRIGGER IF NOT EXISTS mirror_blob_delete AFTER DELETE ON main.package_blobs
         BEGIN INSERT INTO mirror_changes (what, a) VALUES ('blob-delete', OLD.hash); END;" ]
  @ state "commits" [ "hash" ]
  @ state "branches" [ "id" ]
  @ state "branch_name_bases" [ "branch_id"; "owner"; "modules"; "name" ]
  @ state "conflicts" [ "id" ]
  @ state "review_verdicts" [ "branch_id"; "item_name"; "item_hash"; "reviewer" ]
  |> String.concat "\n"


/// Where the store stands, as the `at` line says it: the newest op row, the newest commit row, how
/// many name bases there are, and a digest of the branches and conflicts. An insert, a commit, a
/// merge, an archive, a rename, a conflict or a name base moves it; a removal alone does not, and
/// the `pending` file covers a crash after one. Cheap: nothing here reads more than a few pages.
let positionSql =
  "SELECT
     coalesce((SELECT max(seq) FROM package_ops), 0) AS seq,
     coalesce((SELECT max(rowid) FROM commits), 0) AS commits,
     (SELECT count(*) FROM branch_name_bases) AS bases,
     coalesce((SELECT group_concat(id || ' ' || name || ' ' || parent_id || ' '
                 || coalesce(merged_at, '') || ' ' || coalesce(archived_at, ''), '|')
               FROM branches), '')
     || '/' || coalesce((SELECT group_concat(id || ' ' || status || ' ' || branch_id
                 || ' ' || coalesce(resolved_by, ''), '|') FROM conflicts), '')
     || '/' || coalesce((SELECT max(rowid) FROM package_blobs), 0) AS rest"

/// The position <param positionSql>'s row says. The digest is FNV-1a: it only has to change when
/// the rows do, and SHA-256's first use costs a start more than the rest of this together.
let positionOf
  (seq : int64)
  (commits : int64)
  (bases : int64)
  (rest : string)
  : string =
  let digest =
    Text.Encoding.UTF8.GetBytes rest
    |> Array.fold
      (fun h b -> (h ^^^ uint64 b) * 1099511628211UL)
      14695981039346656037UL
  line [ string seq; string commits; string bases; digest.ToString("x16") ]

let position (conn : SqliteConnection) : string =
  match
    rows conn positionSql [] (fun r ->
      positionOf (r.GetInt64 0) (r.GetInt64 1) (r.GetInt64 2) (r.GetString 3))
  with
  | [ p ] -> p
  | found -> Exception.raiseInternal "the store's position" [ "rows", found ]


// -- lines ------------------------------------------------------------------------------

/// An op's row, read inside the transaction that wrote it.
type private OpRow =
  {
    id : string
    branch : string
    authoredOn : string
    blob : byte[]
    commit : string
    source : string
    created : string
    ts : string
    author : string
    /// Arrived in a build's embedded seed (`seed_ops`)
    seed : bool
  }

let private opColumns =
  "seq, id, branch_id, authored_on, op_blob, coalesce(commit_hash, ''), source, created_at, origin_ts,
   EXISTS (SELECT 1 FROM seed_ops s WHERE s.op_id = package_ops.id), author"

let private readOp (r : SqliteDataReader) : string * OpRow =
  (text r 0,
   { id = text r 1
     branch = text r 2
     authoredOn = text r 3
     blob = r.GetValue 4 :?> byte[]
     commit = text r 5
     source = text r 6
     created = text r 7
     ts = text r 8
     seed = r.GetInt64 9 <> 0L
     author = text r 10 })

let private opMetaLine (o : OpRow) : string =
  line
    [ "opmeta"
      o.branch
      o.id
      o.commit
      o.created
      o.authoredOn
      o.source
      o.author
      (if o.seed then "1" else "0") ]

/// A truth table other than the op log: how to read its rows, and the lines a row (or its absence)
/// becomes. `key` names the columns its triggers note.
type private Table =
  { name : string
    columns : string
    key : List<string>
    order : string
    lines : List<string> -> List<string>
    gone : List<string> -> string }

let private locationOf (owner : string) (modules : string) (name : string) : string =
  String.concat
    "."
    ([ owner ] @ (if modules = "" then [] else [ modules ]) @ [ name ])

let private tables : List<Table> =
  [ { name = "branches"
      columns = "id, parent_id, name, created_at, merged_at, archived_at, owner"
      key = [ "id" ]
      order = "created_at, rowid"
      lines =
        fun fields ->
          match fields with
          | [ id; parent; name; created; merged; archived; owner ] ->
            line [ "branch"; id; parent; name; created; owner ]
            :: (if merged = "" && archived = "" then
                  []
                else
                  [ line [ "branch-state"; id; merged; archived ] ])
          | _ -> []
      gone = fun key -> line ("branch-drop" :: key) }
    { name = "commits"
      columns =
        "hash, branch_id, message, origin_ts, created_at, parent, housekeeping"
      key = [ "hash" ]
      order = "rowid"
      lines =
        fun fields ->
          match fields with
          | [ hash; branch; message; originTs; created; parent; housekeeping ] ->
            [ line
                [ "commit-row"
                  hash
                  branch
                  hex message
                  originTs
                  created
                  parent
                  housekeeping ] ]
          | _ -> []
      gone = fun key -> line ("commit-row-drop" :: key) }
    // sync's: review verdicts travel with their branch
    { name = "review_verdicts"
      columns =
        "branch_id, item_name, item_hash, reviewer, verdict, note, created_at"
      key = [ "branch_id"; "item_name"; "item_hash"; "reviewer" ]
      order = "rowid"
      lines = fun fields -> [ line ("verdict" :: List.map hex fields) ]
      gone = fun key -> line ("verdict-drop" :: List.map hex key) }
    { name = "conflicts"
      columns =
        "id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to,
         reason, status, resolved_by, origin_ts, created_at, branch_id"
      key = [ "id" ]
      order = "rowid"
      lines = fun fields -> [ line ("conflict" :: List.map hex fields) ]
      gone = fun key -> line ("conflict-drop" :: List.map hex key) }
    { name = "branch_name_bases"
      columns = "branch_id, owner, modules, name, base_hash"
      key = [ "branch_id"; "owner"; "modules"; "name" ]
      order = "rowid"
      lines =
        fun fields ->
          match fields with
          | [ branch; owner; modules; name; hash ] ->
            [ line [ "base"; branch; locationOf owner modules name; hash ] ]
          | _ -> []
      gone =
        fun key ->
          match key with
          | [ branch; owner; modules; name ] ->
            line [ "base-drop"; branch; locationOf owner modules name ]
          | _ -> "" } ]

/// <param table>'s rows as lines: every row, or the row at <param key>.
let private tableLines
  (conn : SqliteConnection)
  (table : Table)
  (key : Option<List<string>>)
  : List<string> =
  match key with
  | None ->
    rows
      conn
      $"SELECT {table.columns} FROM {table.name} ORDER BY {table.order}"
      []
      texts
    |> List.collect table.lines
  | Some key ->
    let names = key |> List.mapi (fun i _ -> $"@k{i}")
    let where =
      List.zip table.key names
      |> List.map (fun (column, name) -> $"{column} = {name}")
      |> String.concat " AND "
    match
      rows
        conn
        $"SELECT {table.columns} FROM {table.name} WHERE {where}"
        (List.zip names key)
        texts
    with
    | [ fields ] -> table.lines fields
    | _ -> [ table.gone key ]


let private locationKey (l : PT.ItemLocation) : string =
  String.concat "." (l.owner :: l.modules @ [ l.name ])

let private packageLocationKey (l : PT.PackageLocation) : string =
  match l with
  | PT.PackageLocation.Module m -> String.concat "." (m.owner :: m.modules)
  | PT.PackageLocation.Fn l
  | PT.PackageLocation.Type l
  | PT.PackageLocation.Value l
  | PT.PackageLocation.Trait l
  | PT.PackageLocation.TraitImpl l
  | PT.PackageLocation.Test l
  | PT.PackageLocation.Secret l -> locationKey l

let private hashText (PT.Hash h) : string = h

let private referenceKey (r : PT.Reference) : string =
  r.kind.toString () + ":" + hashText r.hash

/// A deprecation's target: `kind:hash`, the kind being the location's; "" for a module's.
let private targetKey (l : PT.PackageLocation) (target : Option<PT.Hash>) : string =
  let kind =
    match l with
    | PT.PackageLocation.Module _ -> None
    | PT.PackageLocation.Fn _ -> Some PT.ItemKind.Fn
    | PT.PackageLocation.Type _ -> Some PT.ItemKind.Type
    | PT.PackageLocation.Value _ -> Some PT.ItemKind.Value
    | PT.PackageLocation.Trait _ -> Some PT.ItemKind.Trait
    | PT.PackageLocation.TraitImpl _ -> Some PT.ItemKind.TraitImpl
    | PT.PackageLocation.Test _ -> Some PT.ItemKind.Test
    | PT.PackageLocation.Secret _ -> Some PT.ItemKind.Secret
  match kind, target with
  | Some kind, Some h -> kind.toString () + ":" + hashText h
  | _ -> ""

let private docPartKey (p : PT.DocPart) : string =
  match p with
  | PT.DocPart.WholeItem -> "item"
  | PT.DocPart.RecordField name -> "record-field/" + name
  | PT.DocPart.EnumCase name -> "enum-case/" + name
  | PT.DocPart.Parameter i -> $"parameter/{i}"
  | PT.DocPart.ParameterName i -> $"parameter-name/{i}"

/// An op line's fields after its stamp: kind, location, second location, target, extra and
/// dependencies (`hash kind location`, joined by `|`). For an item, `extra` is its doc comment on
/// one line.
let private fieldsOf (op : PT.PackageOp) : List<string> =
  let item kind hash (description : string) (deps : List<DE.Dependency>) =
    let deps =
      deps
      |> List.distinct
      |> List.map (fun d ->
        String.concat
          " "
          [ hashText d.hash
            d.itemKind.toString ()
            d.location |> Option.map locationKey |> Option.defaultValue "" ])
      |> String.concat "|"
    [ "add-" + kind
      ""
      ""
      kind + ":" + hashText hash
      description.Replace("\n", "\r").Replace("\t", "\r")
      deps ]
  let at kind location location2 target extra =
    [ kind; location; location2; target; extra; "" ]
  match op with
  | PT.PackageOp.AddType t -> item "type" t.hash t.description (DE.extractFromType t)
  | PT.PackageOp.AddValue v ->
    item "value" v.hash v.description (DE.extractFromValue v)
  | PT.PackageOp.AddFn f -> item "fn" f.hash f.description (DE.extractFromFn f)
  | PT.PackageOp.AddTrait t ->
    item "trait" t.hash t.description (DE.extractFromTrait t)
  | PT.PackageOp.AddTraitImpl i ->
    item "impl" i.hash i.description (DE.extractFromImpl i)
  | PT.PackageOp.AddTest t -> item "test" t.hash t.description (DE.extractFromTest t)
  | PT.PackageOp.AddSecret s -> item "secret" s.hash s.description []
  | PT.PackageOp.SetName(l, target, _) ->
    at "set-name" (locationKey l) "" (referenceKey target) ""
  | PT.PackageOp.Unbind(l, _) -> at "unbind" (packageLocationKey l) "" "" ""
  | PT.PackageOp.Rename(old, renamed, target, _, _) ->
    at "rename" (locationKey old) (locationKey renamed) (referenceKey target) ""
  | PT.PackageOp.Deprecate(l, target, _, _, _) ->
    at "deprecate" (packageLocationKey l) "" (targetKey l target) "deprecated"
  | PT.PackageOp.Undeprecate(l, target, _) ->
    at "undeprecate" (packageLocationKey l) "" (targetKey l target) "undeprecated"
  | PT.PackageOp.UpdateDoc(l, part, _, _, _) ->
    at "update-doc" (packageLocationKey l) "" "" (docPartKey part)
  | PT.PackageOp.Decision(_, l, _, PT.DecisionKind.Override target)
  | PT.PackageOp.Decision(_, l, _, PT.DecisionKind.Restore(_, target, _)) ->
    at "decision" (locationKey l) "" (referenceKey target) ""
  | PT.PackageOp.Decision(_, l, _, PT.DecisionKind.Ack _) ->
    at "decision" (locationKey l) "" "" ""
  | PT.PackageOp.SetReferenceNames(l, target, _, _) ->
    at "reference-names" (locationKey l) "" (referenceKey target) ""

let private addsAnItem (op : PT.PackageOp) : bool =
  match op with
  | PT.PackageOp.AddType _
  | PT.PackageOp.AddValue _
  | PT.PackageOp.AddFn _
  | PT.PackageOp.AddTrait _
  | PT.PackageOp.AddTraitImpl _
  | PT.PackageOp.AddTest _
  | PT.PackageOp.AddSecret _ -> true
  | _ -> false


// -- records ----------------------------------------------------------------------------

/// What goes into a record's header: a line as it is, or an op, whose line and blob are made when
/// the record is.
type private Piece =
  | Line of string
  | Op of OpRow
  /// a `package_blobs` row: its hash and bytes
  | Blob of string * byte[]

/// Where the log stands: the byte after its last good record, where that record starts, its check,
/// the end of the pack's last item, and the last `at` ("" before the first).
type Tail =
  { offset : int64; start : int64; check : byte[]; pack : int64; position : string }

let private emptyTail : Tail =
  { offset = 0L; start = 0L; check = Array.zeroCreate 8; pack = 0L; position = "" }

let private u32 (n : int) : byte[] =
  let b = Array.zeroCreate<byte> 4
  Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span<byte>(b), uint32 n)
  b

let private readU32 (b : byte[]) (at : int) : int =
  int (
    Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
      ReadOnlySpan<byte>(b, at, 4)
    )
  )

let private checkOf (previous : byte[]) (body : byte[]) : byte[] =
  Security.Cryptography.SHA256.HashData(Array.append previous body)
  |> Array.take 8

/// A record of <param pieces> after <param tail>: the pack's new bytes, the framed record, and
/// where the log stands after it. <param at> is its `at` line's position, if it has one.
let private record
  (tail : Tail)
  (pieces : List<Piece>)
  (at : Option<string>)
  : byte[] * byte[] * Tail =
  let (pack, _, data, _, lines) =
    pieces
    |> List.fold
      (fun
           (pack : List<byte[]>,
            packEnd : int64,
            data : List<byte[]>,
            dataEnd : int,
            lines : List<string>)
           piece ->
        match piece with
        | Line l -> (pack, packEnd, data, dataEnd, l :: lines)
        | Blob(hash, bytes) ->
          (bytes :: pack,
           packEnd + int64 bytes.Length,
           data,
           dataEnd,
           line [ "blob"; hash; $"pack:{packEnd}:{bytes.Length}" ] :: lines)
        | Op o ->
          let op =
            try
              Some(BS.PT.PackageOp.deserialize o.id o.blob)
            with _ ->
              None
          let fields =
            match op with
            | Some op -> fieldsOf op
            | None -> [ "unknown"; ""; ""; ""; ""; "" ]
          let length = o.blob.Length
          let (pack, packEnd, data, dataEnd, where) =
            if Option.exists addsAnItem op then
              (o.blob :: pack,
               packEnd + int64 length,
               data,
               dataEnd,
               $"pack:{packEnd}:{length}")
            else
              (pack,
               packEnd,
               o.blob :: data,
               dataEnd + length,
               $"rec:{dataEnd}:{length}")
          let opLine =
            match fields with
            | [ kind; location; location2; target; extra; deps ] ->
              line
                [ "op"
                  o.id
                  o.branch
                  (if o.commit = "" then "1" else "0")
                  o.ts
                  kind
                  location
                  location2
                  target
                  extra
                  where
                  deps ]
            | _ -> ""
          (pack, packEnd, data, dataEnd, opMetaLine o :: opLine :: lines))
      ([], tail.pack, [], 0, [])
  let lines =
    List.rev lines @ (at |> Option.map (fun p -> "at\t" + p) |> Option.toList)
  let header = Text.Encoding.UTF8.GetBytes(String.concat "\n" lines)
  let body = Array.concat (u32 header.Length :: header :: List.rev data)
  let check = checkOf tail.check body
  let framed = Array.concat [ u32 body.Length; check; body ]
  let packBytes = Array.concat (List.rev pack)
  (packBytes,
   framed,
   { offset = tail.offset + int64 framed.Length
     start = tail.offset
     check = check
     pack = tail.pack + int64 packBytes.Length
     position = Option.defaultValue tail.position at })


/// The good records of <param bytes>, which start at <param tail>'s offset, from the first to the
/// first that is torn or does not chain; and where the log stands after them.
let private scan (tail : Tail) (bytes : byte[]) : Tail =
  let rec go (tail : Tail) (at : int) =
    if bytes.Length - at < 16 then
      tail
    else
      let length = readU32 bytes at
      let headerLength = readU32 bytes (at + 12)
      if
        length < 4 || length > bytes.Length - at - 12 || headerLength > length - 4
      then
        tail
      else
        let body = Array.sub bytes (at + 12) length
        let check = Array.sub bytes (at + 4) 8
        if checkOf tail.check body <> check then
          tail
        else
          let header = Text.Encoding.UTF8.GetString(body, 4, headerLength)
          let folded =
            header.Split('\n')
            |> Array.fold
              (fun (t : Tail) l ->
                let fields = l.Split('\t')
                match fields with
                | [| "at"; _; _; _; _ |] -> { t with position = l.Substring 3 }
                | _ when fields.Length = 12 && fields[0] = "op" ->
                  match fields[10].Split(':') with
                  | [| "pack"; offset; length |] ->
                    { t with pack = max t.pack (int64 offset + int64 length) }
                  | _ -> t
                | _ -> t)
              tail
          go
            { folded with
                offset = tail.offset + int64 (at + 12 + length)
                start = tail.offset + int64 at
                check = check }
            (at + 12 + length)
  go tail 0

let private tailText (t : Tail) : string =
  line
    [ string t.offset
      string t.start
      Convert.ToHexString(t.check).ToLowerInvariant()
      string t.pack
      t.position ]

let private readFrom (file : FileStream) (offset : int64) : byte[] =
  let count = int (max 0L (file.Length - offset))
  let bytes = Array.zeroCreate<byte> count
  file.Position <- offset
  file.ReadExactly(bytes, 0, count)
  bytes

/// Where the log stands: from the `tail` file beside it when the log still holds the record it
/// names, else from the start, then over any records past it.
let private readTail (log : FileStream) (dir : string) : Tail =
  let saved =
    try
      match
        File.ReadAllText(Path.Combine(dir, "tail")).Split('\t') |> List.ofArray
      with
      | offset :: start :: check :: pack :: position ->
        Some
          { offset = int64 offset
            start = int64 start
            check = Convert.FromHexString check
            pack = int64 pack
            position = String.concat "\t" position }
      | _ -> None
    with _ ->
      None
  let holds (t : Tail) =
    t.offset = 0L
    || (t.offset <= log.Length
        && t.offset - t.start > 12L
        && (let head =
              log.Position <- t.start
              let b = Array.zeroCreate<byte> 12
              log.ReadExactly(b, 0, 12)
              b
            int64 (readU32 head 0) = t.offset - t.start - 12L
            && Array.sub head 4 8 = t.check))
  let start =
    match saved with
    | Some t when holds t -> t
    | _ -> emptyTail
  scan start (readFrom log start.offset)


// -- the writer -------------------------------------------------------------------------

let private openLog (dir : string) : FileStream =
  openShared (Path.Combine(dir, "log")) FileMode.OpenOrCreate

/// The one writer: the log, flocked as the engine's writer flocks it. Closing it unlocks.
let private lockLog (dir : string) : FileStream =
  let log = openLog dir
  flock log LibExecution.HostPosix.LOCK_EX
  log

/// Append <param records> after <param tail>, the last with the `at` line for <param position>:
/// the pack first, synced, then the log, synced, then the `tail` file.
let private append
  (log : FileStream)
  (dir : string)
  (tail : Tail)
  (records : List<List<Piece>>)
  (position : string)
  : unit =
  let last = List.length records - 1
  let (packs, framed, after) =
    records
    |> List.indexed
    |> List.fold
      (fun (packs, framed, t) (i, pieces) ->
        let (p, f, t) = record t pieces (if i = last then Some position else None)
        (p :: packs, f :: framed, t))
      ([], [], tail)
  do
    use pack =
      new FileStream(
        Path.Combine(dir, "pack"),
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.ReadWrite
      )
    pack.SetLength tail.pack
    pack.Position <- tail.pack
    for p in List.rev packs do
      pack.Write(p, 0, p.Length)
    pack.Flush true
  log.SetLength tail.offset
  log.Position <- tail.offset
  for f in List.rev framed do
    log.Write(f, 0, f.Length)
  log.Flush true
  File.WriteAllText(Path.Combine(dir, "tail"), tailText after)

let rec private chunks (n : int) (xs : List<'a>) : List<List<'a>> =
  if List.length xs <= n then
    [ xs ]
  else
    List.take n xs :: chunks n (List.skip n xs)

/// The whole store as records: the format, then every branch, commit, conflict and name base,
/// then every op in seq order, 500 to a record.
let private everything (conn : SqliteConnection) : List<List<Piece>> =
  let state =
    tables |> List.collect (fun t -> tableLines conn t None) |> List.map Line
  let ops =
    rows conn $"SELECT {opColumns} FROM package_ops ORDER BY seq" [] readOp
    |> List.map (snd >> Op)
  let blobs =
    rows conn "SELECT hash, bytes FROM package_blobs ORDER BY rowid" [] (fun r ->
      Blob(text r 0, r.GetValue 1 :?> byte[]))
  [ Line(line [ "format"; string version ]) ] :: chunks 500 (state @ ops @ blobs)


/// A change a trigger noted.
type private Change = { what : string; keys : List<string> }

/// A `package_blobs` row as a piece, or its `blob-drop` line once it is gone.
let private blobPiece (conn : SqliteConnection) (hash : string) : Piece =
  match
    rows
      conn
      "SELECT bytes FROM package_blobs WHERE hash = @h"
      [ "@h", hash ]
      (fun r -> r.GetValue 0 :?> byte[])
  with
  | [ bytes ] -> Blob(hash, bytes)
  | _ -> Line(line [ "blob-drop"; hash ])

/// Consecutive runs of <param xs> that share a key; None never joins a run.
let private runs (key : 'a -> Option<'k>) (xs : List<'a>) : List<List<'a>> =
  List.foldBack
    (fun x acc ->
      match acc with
      | (head :: _ as run) :: rest when Option.isSome (key x) && key x = key head ->
        (x :: run) :: rest
      | _ -> [ x ] :: acc)
    xs
    []

/// What <param changes> did, 500 ops or lines to a record: an op added is its line, ops removed
/// are a `drop`, ops moved to another branch a `move`, ops committed a `commit` (with their
/// `opmeta` again), and any other row written is its lines as it stands now (or its `-drop`
/// line), once, where it was last written.
let private delta
  (conn : SqliteConnection)
  (changes : List<Change>)
  : List<List<Piece>> =
  let seqOf c = c.keys |> List.tryHead |> Option.defaultValue ""
  let added =
    changes |> List.filter (fun c -> c.what = "op") |> List.map seqOf |> Set.ofList
  let ops =
    let seqs =
      changes
      |> List.filter (fun c -> c.what = "op" || c.what = "op-update")
      |> List.map seqOf
      |> List.distinct
    if List.isEmpty seqs then
      Map.empty
    else
      rows
        conn
        $"SELECT {opColumns} FROM package_ops
          WHERE seq IN (SELECT value FROM json_each(@seqs))"
        [ "@seqs", "[" + String.concat "," seqs + "]" ]
        readOp
      |> Map.ofList
  let lastWrite =
    changes |> List.indexed |> List.map (fun (i, c) -> (c, i)) |> Map.ofList
  let tableNamed name = tables |> List.tryFind (fun t -> t.name = name)
  let events =
    changes
    |> List.indexed
    |> List.choose (fun (i, c) ->
      match c.what, c.keys with
      | "op", seq :: _ -> Map.tryFind seq ops |> Option.map (fun o -> Choice1Of4 o)
      | "op-update", seq :: oldBranch :: oldCommit :: _ when
        not (added.Contains seq)
        ->
        Map.tryFind seq ops
        |> Option.map (fun o -> Choice2Of4(oldBranch, oldCommit, o))
      | "op-delete", seq :: branch :: id :: _ when not (added.Contains seq) ->
        Some(Choice3Of4(branch, id))
      // a sync's apply names the store what it wrote came from (`syncApply`)
      | "from", peer :: _ -> Some(Choice4Of4 [ Line(line [ "from"; peer ]) ])
      // and says where the ops it dropped were merged
      | "moved", from :: into :: ids :: _ ->
        Some(Choice4Of4 [ Line(line [ "moved"; from; into; ids ]) ])
      | ("blob" | "blob-delete"), hash :: _ when Map.tryFind c lastWrite = Some i ->
        Some(Choice4Of4 [ blobPiece conn hash ])
      | name, keys when Map.tryFind c lastWrite = Some i ->
        tableNamed name
        |> Option.map (fun t ->
          Choice4Of4(
            tableLines conn t (Some(List.take t.key.Length keys)) |> List.map Line
          ))
      | _ -> None)
  let key event =
    match event with
    | Choice2Of4(oldBranch, oldCommit, (o : OpRow)) ->
      Some(line [ "update"; oldBranch; oldCommit; o.branch; o.commit ])
    | Choice3Of4(branch, _) -> Some(line [ "drop"; branch ])
    | _ -> None
  let pieces =
    runs key events
    |> List.collect (fun run ->
      match run with
      | [ Choice1Of4 o ] -> [ Op o ]
      | [ Choice4Of4 pieces ] -> pieces
      | Choice3Of4(branch, _) :: _ ->
        let ids =
          run
          |> List.choose (fun e ->
            match e with
            | Choice3Of4(_, id) -> Some id
            | _ -> None)
        [ Line(line [ "drop"; branch; String.concat "," ids ]) ]
      | Choice2Of4(oldBranch, oldCommit, first) :: _ ->
        let moved =
          run
          |> List.choose (fun e ->
            match e with
            | Choice2Of4(_, _, o) -> Some o
            | _ -> None)
        let ids = moved |> List.map (fun o -> o.id) |> String.concat ","
        (if oldBranch <> first.branch then
           [ Line(line [ "move"; oldBranch; first.branch; ids ]) ]
         else
           [])
        @ (if oldCommit = "" && first.commit <> "" then
             [ Line(line [ "commit"; first.branch; first.commit; ids ]) ]
           else
             [])
        @ (moved |> List.map (opMetaLine >> Line))
      | _ -> [])
  chunks 500 pieces

let private readChanges (conn : SqliteConnection) : List<Change> =
  let found =
    rows conn "SELECT what, coalesce(a, ''), coalesce(b, ''), coalesce(c, ''), coalesce(d, '')
       FROM temp.mirror_changes ORDER BY n" [] (fun r ->
      { what = text r 0; keys = [ text r 1; text r 2; text r 3; text r 4 ] })
  if not (List.isEmpty found) then exec conn "DELETE FROM temp.mirror_changes"
  found

let private seqAt (position : string) : string =
  match position.Split('\t') with
  | [| seq; _; _; _ |] -> seq
  | _ -> ""

/// Set before a transaction commits and cleared once its record is in: a crash between the two
/// leaves it, and the next start rebuilds.
let private pendingIn (dir : string) : string = Path.Combine(dir, "pending")

let private failed (e : exn) : unit =
  Telemetry.event "storeMirror.failed" [ "error", e.Message ]


// -- the hooks ------------------------------------------------------------------------

/// A write transaction on a store with a mirror: its connection, the mirror, and where the store
/// stood when the transaction began.
type Watch = { conn : SqliteConnection; dir : string; before : string }

/// Called right after `BEGIN IMMEDIATE`: None when the store has no mirror.
let watch (conn : SqliteConnection) : Option<Watch> =
  try
    let dir = dirOf conn.DataSource
    if Directory.Exists dir then
      let installed =
        rows
          conn
          "SELECT 1 FROM temp.sqlite_master WHERE name = 'mirror_changes'"
          []
          texts
      if List.isEmpty installed then exec conn triggers
      Some { conn = conn; dir = dir; before = position conn }
    else
      None
  with e ->
    failed e
    None

/// Commit through <param doCommit>, and append what the transaction changed. Nothing here can stop
/// the commit: a mirror that fails to keep up is behind, and the next start rebuilds it.
let commit (w : Watch) (doCommit : unit -> unit) : unit =
  let pending =
    try
      match readChanges w.conn with
      | [] -> None
      | changes ->
        let log = lockLog w.dir
        try
          let tail = readTail log w.dir
          let after = position w.conn
          let current =
            tail.position = w.before && not (File.Exists(pendingIn w.dir))
          File.WriteAllText(pendingIn w.dir, "")
          if seqAt after = "0" then
            // emptied, as a reload's purge empties it before it fills it again: what follows is
            // the whole store, so the next start makes the mirror afresh rather than every
            // write of the refill appending to it
            Some(log, tail, None, after)
          elif current then
            Some(log, tail, Some(delta w.conn changes), after)
          else
            // behind: start again from what the store holds
            Some(log, emptyTail, Some(everything w.conn), after)
        with e ->
          log.Dispose()
          raise e
    with e ->
      failed e
      None
  try
    doCommit ()
    match pending with
    | Some(log, tail, records, after) ->
      try
        match records with
        | Some records ->
          append log w.dir tail records after
          File.Delete(pendingIn w.dir)
        | None -> Directory.Delete(w.dir, true)
      with e ->
        failed e
    | None -> ()
  finally
    pending |> Option.iter (fun (log, _, _, _) -> log.Dispose())

/// Is the mirror of the store at <param dbPath> where the store stands, at <param now>? A look
/// without a lock, since nearly every start finds it so.
let isCurrent (dbPath : string) (now : string) : bool =
  try
    let dir = dirOf dbPath
    File.Exists(Path.Combine(dir, "log"))
    && not (File.Exists(pendingIn dir))
    && (use log = openLog dir
        (readTail log dir).position = now)
  with e ->
    failed e
    false

/// Make the mirror of the store <param conn> is open on, at <param dbPath>, afresh from what the
/// store holds, unless it turns out to be current once the locks are held.
let rebuild (conn : SqliteConnection) (dbPath : string) : unit =
  try
    let dir = dirOf dbPath
    Directory.CreateDirectory dir |> ignore<DirectoryInfo>
    exec conn "PRAGMA busy_timeout=5000; BEGIN IMMEDIATE"
    let log =
      try
        lockLog dir
      with e ->
        exec conn "ROLLBACK"
        raise e
    try
      let plan =
        try
          let now = position conn
          if
            (readTail log dir).position = now && not (File.Exists(pendingIn dir))
          then
            None
          else
            Some(everything conn, now)
        finally
          exec conn "ROLLBACK"
      plan
      |> Option.iter (fun (records, now) ->
        append log dir emptyTail records now
        File.Delete(pendingIn dir))
    finally
      log.Dispose()
  with e ->
    failed e
