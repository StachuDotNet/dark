/// The store's tables, as `migrations/schema/*.sql` declares them.
///
/// The schema is replayed against an existing store: `CREATE ... IF NOT EXISTS` adds what the store
/// lacks and leaves the rest alone. Only a release step changes a table that is already there
/// (`LibDB.Releases`), so a store whose tables still differ from the schema is refused (`mismatch`).
module LibDB.StoreSchema

open Fumble
open LibDB.Sqlite

open Prelude


let private statements (schemaSql : string) : string[] =
  // Comments FIRST, then split. The schema's comments contain semicolons ("NULL = the branch's
  // draft."), so splitting first cuts statements in half and SQLite reports "incomplete input".
  // No `--` appears inside a string literal in that file, so truncating at one is safe here.
  let stripped =
    schemaSql.Split('\n')
    |> Array.map (fun line ->
      match line.IndexOf "--" with
      | -1 -> line
      | i -> line.Substring(0, i))
    |> String.concat "\n"

  // A trigger's body is statements of its own, each ending in `;`, so a `CREATE TRIGGER` runs on
  // to the `END` that closes it.
  let isOpenTrigger (st : string) =
    let upper = st.ToUpperInvariant()
    upper.StartsWith "CREATE TRIGGER"
    && not (System.Text.RegularExpressions.Regex.IsMatch(upper, @"\bEND$"))

  stripped.Split(';')
  |> Array.map (fun st -> st.Trim())
  |> Array.filter (fun st -> st <> "")
  |> Array.fold
    (fun statements piece ->
      match statements with
      | trigger :: rest when isOpenTrigger trigger -> $"{trigger};\n{piece}" :: rest
      | _ -> piece :: statements)
    []
  |> List.rev
  |> Array.ofList

let private isTable (st : string) =
  st.StartsWith("CREATE TABLE", System.StringComparison.OrdinalIgnoreCase)

let private run (store : Store) (statements : string[]) : unit =
  use conn = LibDB.Sqlite.connect store
  Telemetry.countBy "sql.schema" (int64 statements.Length)
  for st in statements do
    use cmd = conn.CreateCommand()
    cmd.CommandText <- st
    cmd.ExecuteNonQuery() |> ignore<int>


/// Indexes and triggers: after the release steps, since one may name a column a step added.
let private isIndex (st : string) =
  st.StartsWith("CREATE INDEX", System.StringComparison.OrdinalIgnoreCase)
  || st.StartsWith("CREATE UNIQUE INDEX", System.StringComparison.OrdinalIgnoreCase)
  || st.StartsWith("CREATE TRIGGER", System.StringComparison.OrdinalIgnoreCase)

/// Create the tables, seeded rows and indexes the store lacks, in file order.
let apply (store : Store) (schemaSql : string) : unit =
  run store (statements schemaSql)

/// The tables and seeded rows the store lacks. Before the release steps, so every table a step
/// names exists.
let applyTables (store : Store) (schemaSql : string) : unit =
  run store (statements schemaSql |> Array.filter (isIndex >> not))

/// The indexes and triggers the store lacks. After the release steps, since one may name a column a step added.
let applyIndexes (store : Store) (schemaSql : string) : unit =
  run store (statements schemaSql |> Array.filter isIndex)


/// The schema's tables, made in memory: what the store's are compared with.
let private declared (schemaSql : string) : Microsoft.Data.Sqlite.SqliteConnection =
  let fresh = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:")
  fresh.Open()
  for st in statements schemaSql |> Array.filter isTable do
    use cmd = fresh.CreateCommand()
    cmd.CommandText <- st
    cmd.ExecuteNonQuery() |> ignore<int>
  fresh

let private rowsOf
  (conn : Microsoft.Data.Sqlite.SqliteConnection)
  (sql : string)
  (table : string)
  : List<List<string>> =
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  cmd.Parameters.AddWithValue("@t", table)
  |> ignore<Microsoft.Data.Sqlite.SqliteParameter>
  use r = cmd.ExecuteReader()
  [ while r.Read() do
      yield
        List.init r.FieldCount (fun i ->
          if r.IsDBNull i then "" else string (r.GetValue i)) ]

let private first (row : List<string>) : string =
  match row with
  | x :: _ -> x
  | [] -> ""

let private tablesSql =
  "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE @t"
let private columnsSql =
  "SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info(@t)"

let private storeColumns (store : Store) (table : string) : Set<string> =
  Sql.query store "SELECT name FROM pragma_table_info(@t)"
  |> Sql.parameters [ "t", Sql.string table ]
  |> Sql.executeRows (fun read -> read.string "name")
  |> Set.ofList

/// How the store's tables differ from the schema's, if they do. A table the store does not have yet
/// is no difference: `apply` adds it.
let mismatch (store : Store) (schemaSql : string) : Option<string> =
  use fresh = declared schemaSql
  rowsOf fresh tablesSql "sqlite_%"
  |> List.tryPick (fun row ->
    let table = first row
    let want = rowsOf fresh columnsSql table |> List.map first |> Set.ofList
    let have = storeColumns store table
    if Set.isEmpty have then
      None
    else
      match
        Set.toList (Set.difference want have), Set.toList (Set.difference have want)
      with
      | [], [] -> None
      | missing :: _, _ -> Some $"the `{table}` table has no `{missing}` column"
      | [], extra :: _ ->
        Some $"the `{table}` table has a `{extra}` column this dark does not know")

/// Bring each table the store has to the schema's columns: the ones it lacks added, with their
/// defaults, and the ones the schema no longer has dropped. Only for a store made before the stable
/// cut (`LibDB.Releases.adopt`); after it, a release step changes a table.
let alignColumns (store : Store) (schemaSql : string) : unit =
  use fresh = declared schemaSql
  let statements =
    rowsOf fresh tablesSql "sqlite_%"
    |> List.collect (fun row ->
      let table = first row
      let want = rowsOf fresh columnsSql table
      let have = storeColumns store table
      if Set.isEmpty have then
        []
      else
        let names = want |> List.map first |> Set.ofList
        let added =
          want
          |> List.choose (fun col ->
            match col with
            | [ name; typ; notNull; dflt ] when not (Set.contains name have) ->
              let constraints =
                if dflt = "" then
                  ""
                else
                  (if notNull = "1" then " NOT NULL" else "") + $" DEFAULT {dflt}"
              Some $"ALTER TABLE {table} ADD COLUMN {name} {typ}{constraints}"
            | _ -> None)
        let dropped =
          Set.difference have names
          |> Set.toList
          |> List.map (fun name -> $"ALTER TABLE {table} DROP COLUMN {name}")
        added @ dropped)
  run store (Array.ofList statements)
