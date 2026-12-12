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
      description =
        "Writes the row <param key> of <param db>, replacing any row there."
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
          |> List.map (fun (db, key, json) ->
            DTuple(DString db, DString key, [ DString json ]))
          |> Dval.list (KTTuple(VT.string, VT.string, [ VT.string ]))
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.DbRead ]
      deprecated = NotDeprecated }

    { name = fn "dbName" 0
      typeParams = [ "a" ]
      parameters = [ dbParam ]
      returnType = TString
      description = "The full name <param db> was declared with."
      fn =
        (function
        | _, _, _, [| DDB(db, _) |] -> DString db
        | _ -> incorrectArgs ())
      previewable = Pure
      callEffects = Set.empty
      deprecated = NotDeprecated } ]


let builtins () = LibExecution.Builtin.make [] (fns ())
