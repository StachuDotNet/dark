/// User datastores: `[<DB>] type Signups = Signup` declares one, and `Signups` is its `DB<Signup>`.
/// Rows are JSON text by datastore and key; `Stdlib.DB` turns values into JSON and back.
module Builtins.Matter.Libs.Datastores

open Prelude
open LibExecution.RuntimeTypes
open LibExecution.Builtin.Shortcuts
open LibExecution.Effects

module Dval = LibExecution.Dval
module VT = LibExecution.ValueType
module UserRows = LibDB.UserRows
module RTE = RuntimeError

let private rows (found : List<string * string>) : Dval =
  found
  |> List.map (fun (key, json) -> DTuple(DString key, DString json, []))
  |> Dval.list (KTTuple(VT.string, VT.string, []))

/// The hash of the type a datastore's rows are written as, kept beside each row.
let private typeHash (rowType : ValueType) : string =
  match rowType with
  | ValueType.Known(KTCustomType(FQTypeName.Package(Hash h), _)) -> h
  | _ -> ""

/// A query parameter as the row's JSON holds it, for SQLite to compare with `json_extract`.
let private sqlParam (dv : Dval) : Microsoft.Data.Sqlite.SqliteParameter =
  match dv with
  | DString s -> Fumble.Sql.string s
  | DChar c -> Fumble.Sql.string c
  | DInt64 i -> Fumble.Sql.int64 i
  | DFloat64 f -> Fumble.Sql.double f
  | DBool b -> Fumble.Sql.int64 (if b then 1L else 0L)
  | DUuid u -> Fumble.Sql.string (string u)
  | DDateTime d -> Fumble.Sql.string (LibExecution.DarkDateTime.toIsoString d)
  | _ ->
    RTE.DBQuery "a record or enum value in a filter" |> raiseRTE

let private dbParam = Param.make "db" (TDB(TVariable "a")) ""
let private keyParam = Param.make "key" TString ""

let fns () : List<BuiltInFn> =
  [ { name = fn "dbNamed" 0
      typeParams = [ "a" ]
      parameters = [ Param.make "name" TString "the datastore's full name" ]
      returnType = TDB(TVariable "a")
      description = "The datastore <param name>, holding rows of <typeParam a>."
      fn =
        (function
        | exeState, _, [ typ ], [| DString name |] ->
          DDB(name, TypeReference.toVT exeState.types TST.empty typ)
        | _ -> incorrectArgs ())
      previewable = Pure
      callEffects = Set.empty
      deprecated = NotDeprecated }

    { name = fn "dbSet" 0
      typeParams = [ "a" ]
      parameters = [ dbParam; keyParam; Param.make "json" TString "" ]
      returnType = TUnit
      description = "Writes the row <param key> of <param db>, replacing any row there."
      fn =
        (function
        | _, _, _, [| DDB(db, rowType); DString key; DString json |] ->
          UserRows.set db key (typeHash rowType) json
          DUnit
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbWrite ]
      deprecated = NotDeprecated }

    { name = fn "dbGet" 0
      typeParams = [ "a" ]
      parameters = [ dbParam; keyParam ]
      returnType = TypeReference.option TString
      description = "The row <param key> of <param db>, as JSON."
      fn =
        (function
        | _, _, _, [| DDB(db, _); DString key |] ->
          UserRows.get db key |> Option.map DString |> Dval.option KTString
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead ]
      deprecated = NotDeprecated }

    { name = fn "dbDelete" 0
      typeParams = [ "a" ]
      parameters = [ dbParam; keyParam ]
      returnType = TUnit
      description = "Deletes the row <param key> of <param db>, if there is one."
      fn =
        (function
        | _, _, _, [| DDB(db, _); DString key |] ->
          UserRows.delete db key
          DUnit
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbWrite ]
      deprecated = NotDeprecated }

    { name = fn "dbDeleteAll" 0
      typeParams = [ "a" ]
      parameters = [ dbParam ]
      returnType = TUnit
      description = "Deletes every row of <param db>."
      fn =
        (function
        | _, _, _, [| DDB(db, _) |] ->
          UserRows.deleteAll db
          DUnit
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbWrite ]
      deprecated = NotDeprecated }

    { name = fn "dbRows" 0
      typeParams = [ "a" ]
      parameters = [ dbParam ]
      returnType = TList(TTuple(TString, TString, []))
      description = "Every row of <param db>, as (key, JSON), by key."
      fn =
        (function
        | _, _, _, [| DDB(db, _) |] -> rows (UserRows.all db)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead ]
      deprecated = NotDeprecated }

    { name = fn "dbCount" 0
      typeParams = [ "a" ]
      parameters = [ dbParam ]
      returnType = TInt64
      description = "How many rows <param db> has."
      fn =
        (function
        | _, _, _, [| DDB(db, _) |] -> DInt64(UserRows.count db)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead ]
      deprecated = NotDeprecated }

    { name = fn "dbQuery" 0
      typeParams = [ "a" ]
      parameters =
        [ dbParam
          Param.makeWithArgs "filter" (TFn(NEList.singleton (TVariable "a"), TBool)) "" [ "row" ] ]
      returnType = TList(TTuple(TString, TString, []))
      description =
        "The rows of <param db> that <param filter> keeps, as (key, JSON), by key. The filter runs as SQL, so only those rows are read."
      fn =
        (function
        | exeState, _, [ rowType ], [| DDB(db, _); DApplicable(AppLambda lambda) |] ->
          match LibExecution.RTQueryCompiler.compileApplicable exeState rowType lambda with
          | Ok query ->
            let parameters = query.paramValues |> List.mapi (fun i p -> $"p{i + 1}", sqlParam p)
            rows (UserRows.where db query.sql parameters)
          | Error reason -> RTE.DBQuery reason |> raiseRTE
        | _, _, _, [| DDB _; DApplicable _ |] ->
          RTE.DBQuery "the filter is a named fn; write it as `fun row -> ...`" |> raiseRTE
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead; Effect.Raise ]
      deprecated = NotDeprecated }

    { name = fn "dbRowsOfType" 0
      typeParams = []
      parameters = [ Param.make "typeHash" TString "" ]
      returnType = TList(TTuple(TString, TString, [ TString ]))
      description =
        "Every row written as the type <param typeHash>, in any datastore, as (datastore, key, JSON)."
      fn =
        (function
        | _, _, _, [| DString hash |] ->
          UserRows.ofType hash
          |> List.map (fun (db, key, json) -> DTuple(DString db, DString key, [ DString json ]))
          |> Dval.list (KTTuple(VT.string, VT.string, [ VT.string ]))
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead ]
      deprecated = NotDeprecated }

    { name = fn "dbRetype" 0
      typeParams = []
      parameters = [ Param.make "oldHash" TString ""; Param.make "newHash" TString "" ]
      returnType = TUnit
      description =
        "Rows written as the type <param oldHash> now read as <param newHash>, a new version of it."
      fn =
        (function
        | _, _, _, [| DString from; DString to_ |] ->
          UserRows.retype from to_
          DUnit
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbWrite ]
      deprecated = NotDeprecated } ]


let builtins () = LibExecution.Builtin.make [] (fns ())
