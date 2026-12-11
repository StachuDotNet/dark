/// The rows of the user datastores (`user_rows`): JSON documents, by datastore and key.
///
/// Knows nothing of Dark types: a caller turns values into JSON and back.
module LibDB.UserRows

open Fumble
open LibDB.Sqlite

open Prelude

let set (db : string) (key : string) (typeHash : string) (json : string) : unit =
  Sql.query
    "INSERT INTO user_rows (db, key, data, type_hash) VALUES (@db, @key, @data, @typeHash)
     ON CONFLICT (db, key) DO UPDATE
       SET data = excluded.data, type_hash = excluded.type_hash, updated_at = datetime('now')"
  |> Sql.parameters
    [ "db", Sql.string db
      "key", Sql.string key
      "data", Sql.string json
      "typeHash", Sql.string typeHash ]
  |> Sql.executeStatement

let get (db : string) (key : string) : Option<string> =
  Sql.query "SELECT data FROM user_rows WHERE db = @db AND key = @key"
  |> Sql.parameters [ "db", Sql.string db; "key", Sql.string key ]
  |> Sql.executeRowOption (fun read -> read.string "data")

let delete (db : string) (key : string) : unit =
  Sql.query "DELETE FROM user_rows WHERE db = @db AND key = @key"
  |> Sql.parameters [ "db", Sql.string db; "key", Sql.string key ]
  |> Sql.executeStatement

let deleteAll (db : string) : unit =
  Sql.query "DELETE FROM user_rows WHERE db = @db"
  |> Sql.parameters [ "db", Sql.string db ]
  |> Sql.executeStatement

/// Every row, by key.
let all (db : string) : List<string * string> =
  Sql.query "SELECT key, data FROM user_rows WHERE db = @db ORDER BY key"
  |> Sql.parameters [ "db", Sql.string db ]
  |> Sql.executeRows (fun read -> read.string "key", read.string "data")

let count (db : string) : int64 =
  Sql.query "SELECT COUNT(*) AS n FROM user_rows WHERE db = @db"
  |> Sql.parameters [ "db", Sql.string db ]
  |> Sql.executeRow (fun read -> read.int64 "n")

/// The rows that pass <param whereSql>, a condition over the row's JSON in `data`, by key.
let where
  (db : string)
  (whereSql : string)
  (parameters : List<string * Microsoft.Data.Sqlite.SqliteParameter>)
  : List<string * string> =
  Sql.query
    $"SELECT key, data FROM user_rows WHERE db = @db AND ({whereSql}) ORDER BY key"
  |> Sql.parameters (("db", Sql.string db) :: parameters)
  |> Sql.executeRows (fun read -> read.string "key", read.string "data")

/// Every row written as the type <param typeHash>, in any datastore: (datastore, key, JSON).
let ofType (typeHash : string) : List<string * string * string> =
  Sql.query
    "SELECT db, key, data FROM user_rows WHERE type_hash = @typeHash ORDER BY db, key"
  |> Sql.parameters [ "typeHash", Sql.string typeHash ]
  |> Sql.executeRows (fun read -> read.string "db", read.string "key", read.string "data")

/// Rows written as <param from> now read as <param to>.
let retype (from : string) (to_ : string) : unit =
  Sql.query "UPDATE user_rows SET type_hash = @to WHERE type_hash = @from"
  |> Sql.parameters [ "from", Sql.string from; "to", Sql.string to_ ]
  |> Sql.executeStatement
