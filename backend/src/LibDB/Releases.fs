/// How a store made by an earlier stable dark reaches this build's shape (docs/upgrades.md).
///
/// Forward only, from the stable cut. Store schema 1 is `migrations/schema/00-initial-schema.sql` as
/// the cut shipped it; step N brings a store from schema N-1 to N. A store keeps the number it is at
/// as `store_meta.schema`, and on open runs every step after it, in order, once, after a backup. A
/// store with no number was made before the cut, and is refused before anything is touched.
module LibDB.Releases

open Fumble
open LibDB.Sqlite

open Prelude


let private tableExists (store : Store) (table : string) : bool =
  Sql.query
    store
    "SELECT 1 AS n FROM sqlite_master WHERE type = 'table' AND name = @t"
  |> Sql.parameters [ "t", Sql.string table ]
  |> Sql.executeExists

let private metaTable =
  "CREATE TABLE IF NOT EXISTS store_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)"

let private readMeta (store : Store) (key : string) : Option<string> =
  if not (tableExists store "store_meta") then
    None
  else
    Sql.query store "SELECT value FROM store_meta WHERE key = @key"
    |> Sql.parameters [ "key", Sql.string key ]
    |> Sql.executeRowOption (fun read -> read.string "value")

let private readMetaNumber (store : Store) (key : string) : Option<int64> =
  readMeta store key
  |> Option.bind (fun v ->
    match System.Int64.TryParse v with
    | true, n -> Some n
    | _ -> None)

/// The statement that sets <param key> to <param value>, for a transaction.
let metaStatement (key : string) (value : string) =
  "INSERT OR REPLACE INTO store_meta (key, value) VALUES (@key, @value)",
  [ [ "key", Sql.string key; "value", Sql.string value ] ]

let private writeMeta (store : Store) (pairs : List<string * string>) : unit =
  [ yield metaTable, [ [] ]; for key, value in pairs -> metaStatement key value ]
  |> Sql.executeTransactionSync store
  |> ignore<List<int>>


// ---------------------
// The steps
// ---------------------
//
// APPEND ONLY, numbered from 2. A step is frozen once released: changing what it does reaches no
// store that already ran it, so a fix is a new step. A change to `migrations/schema/*.sql` other
// than a new table or index comes with a step and a new line in
// `backend/testfiles/persisted-formats.txt`; a test fails until both are there.

/// The statements a step runs, each with its rows of parameters (`Sql.executeTransactionSync`).
type Statements =
  List<string * List<List<string * Microsoft.Data.Sqlite.SqliteParameter>>>

/// `run` may read the store to work out what to change, but changes it only through the statements
/// it returns: they run in one transaction with the step's record, so a step is applied and
/// recorded together or not at all.
type Step = { number : int; name : string; run : Store -> Statements }

/// A step that failed, by name. Nothing of it was applied, and the store stays at the step before,
/// so the next start runs it again.
exception StepFailed of step : string * inner : exn

let steps : List<Step> = []

/// The schema version this build brings a store to.
let schemaVersion : int = 1 + List.length steps

/// The schema version this store is at; None for a store made before the cut.
let storedSchema (store : Store) : Option<int> =
  readMetaNumber store "schema" |> Option.map int

/// The blob format this store was last written in.
let storedFormat (store : Store) : Option<uint32> =
  readMetaNumber store "format" |> Option.map uint32

/// The highest op tag a dark that wrote to this store knows. An older dark refuses a store above
/// its own (`refusal`), rather than meet ops of a kind it can't read.
let storedOpTag (store : Store) : Option<int> =
  readMetaNumber store "op_tag" |> Option.map int

/// The `store_meta` rows that say what this build writes: its blob format and its highest op tag.
let writerMeta : List<string * string> =
  [ "format", string LibSerialization.Binary.BaseFormat.CurrentVersion
    "op_tag", string LibSerialization.Binary.Serializers.PT.PackageOp.highestTag ]

/// Record what this build writes, so an older build can tell a newer one has written here.
let recordWriter (store : Store) : unit = writeMeta store writerMeta

/// Stamp a store this build just made as current, so no step runs on it.
let recordFresh (store : Store) : unit =
  writeMeta store (("schema", string schemaVersion) :: writerMeta)

/// Whether the store has nothing in it yet: no ops and no number.
let isFresh (store : Store) : bool =
  Option.isNone (storedSchema store)
  && not (
    tableExists store "package_ops"
    && Sql.query store "SELECT 1 AS n FROM package_ops LIMIT 1" |> Sql.executeExists
  )


/// Run every step in <param steps> after the number recorded under <param key> (<param unrecorded>
/// when there is none), in order. Each step's statements, its new number and the build that ran it
/// (`<key>.step.<n>`) commit as one transaction.
let runSteps
  (store : Store)
  (key : string)
  (unrecorded : int)
  (steps : List<Step>)
  : unit =
  let reached =
    readMetaNumber store key |> Option.map int |> Option.defaultValue unrecorded
  for step in steps do
    if step.number > reached then
      // Progress, not output: on a first run this is the first thing a language server would send
      // its editor, where stdout is the protocol channel.
      System.Console.Error.WriteLine
        $"Running release step {step.number}: {step.name}"
      try
        let history =
          "INSERT OR REPLACE INTO store_meta (key, value)
           VALUES (@key, @build || ' ' || strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))",
          [ [ "key", Sql.string $"{key}.step.{step.number}"
              "build", Sql.string LibConfig.Config.buildHash ] ]
        step.run store @ [ metaStatement key (string step.number); history ]
        |> Sql.executeTransactionSync store
        |> ignore<List<int>>
      with e ->
        raise (StepFailed(step.name, e))

let runPending (store : Store) : unit =
  if steps |> List.map _.number <> [ 2..schemaVersion ] then
    Exception.raiseInternal
      "release steps must be numbered 2, 3, 4..."
      [ "steps",
        steps |> List.map (fun s -> $"{s.number} {s.name}") |> String.concat ", "
        :> obj ]
  runSteps store "schema" schemaVersion steps


// ---------------------
// Stores this build does not open
// ---------------------

/// The stable releases this build follows (`backend/testfiles/stable-releases.txt`, embedded in the
/// CLI). Until one is listed nothing has been promised, so a store made before the cut is taken up
/// (`adopt`) rather than refused.
let stableReleases : List<string> =
  let embedded =
    try
      match System.Reflection.Assembly.GetEntryAssembly() with
      | null -> None
      | entry ->
        use stream = entry.GetManifestResourceStream("stable-releases.txt")
        if isNull stream then
          None
        else
          use reader = new System.IO.StreamReader(stream)
          Some(reader.ReadToEnd())
    with _ ->
      None
  let inTree = LibConfig.Dirs.backendDir + "testfiles/stable-releases.txt"
  embedded
  |> Option.orElseWith (fun () ->
    if System.IO.File.Exists inTree then
      Some(System.IO.File.ReadAllText inTree)
    else
      None)
  |> Option.defaultValue ""
  |> fun text -> text.Split('\n')
  |> Array.map (fun l -> l.Trim())
  |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#"))
  |> List.ofArray

/// Take up a store made before the cut, while no stable release is listed: its tables brought to
/// this schema's columns, and numbered schema 1, so the steps after it run. Its ops are rewritten in
/// this blob format by `Seed.upgradeBlobFormat`.
let adopt (store : Store) (schemaSql : string) : unit =
  StoreSchema.alignColumns store schemaSql
  writeMeta store [ "schema", "1" ]

type Refusal =
  /// Made before the stable cut, and a stable release is listed: nothing carries one across.
  | PreStable
  /// A newer dark has written to it.
  | Newer of why : string

/// Why this build must not open the store, decided before anything is backed up or changed.
/// `refusal`, with <param stable> the stable releases listed.
let refusalGiven (stable : List<string>) (store : Store) : Option<Refusal> =
  let format = LibSerialization.Binary.BaseFormat.CurrentVersion
  let opTag = int LibSerialization.Binary.Serializers.PT.PackageOp.highestTag
  match storedSchema store with
  | None when not (isFresh store) ->
    if List.isEmpty stable then None else Some PreStable
  | Some theirs when theirs > schemaVersion ->
    Some(
      Newer
        $"it is at store schema {theirs}, and this dark knows up to {schemaVersion}"
    )
  | _ ->
    match storedFormat store, storedOpTag store with
    | Some theirs, _ when theirs > format ->
      Some(
        Newer
          $"it holds ops in format {theirs}, and this dark reads up to format {format}"
      )
    | _, Some theirs when theirs > opTag ->
      Some(
        Newer
          $"it holds kinds of op up to tag {theirs}, and this dark knows up to tag {opTag}"
      )
    | _ -> None

let refusal (store : Store) : Option<Refusal> = refusalGiven stableReleases store
