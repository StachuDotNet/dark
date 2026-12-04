/// Does this kernel agree with the package code in the store? Both ways: every package item the
/// kernel looks up by name (`PackageRefs`) is bound in the store, and every builtin the store's
/// code calls is one this kernel has. Read from the store rather than from `packages/`, so it
/// answers for a store grown from a seed too.
module LibDB.KernelRefs

open Prelude

open Fumble
open LibDB.Sqlite

module PT = LibExecution.ProgramTypes
module BS = LibSerialization.Binary.Serialization
module DE = LibDB.DependencyExtractor


type Report =
  {
    /// How many kernel refs there are.
    refs : int
    /// The kernel refs, name and hash, that nothing in the store binds.
    unboundRefs : List<string * string>
    /// How many different builtins the store's code calls.
    builtinsCalled : int
    /// A builtin the store's code calls that this kernel does not have, and one item calling it.
    missingBuiltins : List<string * string>
  }


let private builtinName (b : PT.FQFnName.Builtin) : string =
  if b.version = 0 then b.name else $"{b.name}_v{b.version}"


/// The builtins every live fn, value and test in the store calls, each with one caller.
let private builtinsCalled () : Map<PT.FQFnName.Builtin, string> =
  let bodies (table : string) (kind : string) (body : PT.Hash -> byte[] -> PT.Expr) =
    Sql.query
      $"SELECT DISTINCT l.owner, l.modules, l.name, t.hash, t.pt_def
        FROM locations l JOIN {table} t ON t.hash = l.item_hash
        WHERE l.live = 1 AND l.item_type = '{kind}'"
    |> Sql.executeRows (fun read ->
      let modules = read.string "modules"
      let name =
        [ read.string "owner"; modules; read.string "name" ]
        |> List.filter ((<>) "")
        |> String.concat "."
      (name, body (PT.Hash(read.string "hash")) (read.bytes "pt_def")))

  [ bodies "package_functions" "fn" (fun h bytes ->
      (BS.PT.PackageFn.deserialize h bytes).body)
    bodies "package_values" "value" (fun h bytes ->
      (BS.PT.PackageValue.deserialize h bytes).body)
    bodies "package_tests" "test" (fun h bytes ->
      (BS.PT.PackageTest.deserialize h bytes).body) ]
  |> List.concat
  |> List.collect (fun (caller, body) ->
    DE.builtinsCalledBy body |> Set.toList |> List.map (fun b -> (b, caller)))
  |> List.fold
    (fun acc (b, caller) ->
      if Map.containsKey b acc then acc else Map.add b caller acc)
    Map.empty


/// Check the store against a kernel whose refs are <param refs> (name to hash) and whose builtins
/// are <param builtins>.
let check
  (refs : Map<string, string>)
  (builtins : Set<PT.FQFnName.Builtin>)
  : Report =
  let bound =
    Sql.query
      "SELECT DISTINCT item_hash FROM locations WHERE live = 1 AND item_hash <> ''"
    |> Sql.executeRows (fun read -> read.string "item_hash")
    |> Set.ofList

  let called = builtinsCalled ()

  { refs = Map.count refs
    unboundRefs =
      refs
      |> Map.toList
      |> List.filter (fun (_, hash) -> not (Set.contains hash bound))
    builtinsCalled = Map.count called
    missingBuiltins =
      called
      |> Map.toList
      |> List.filter (fun (b, _) -> not (Set.contains b builtins))
      |> List.map (fun (b, caller) -> (builtinName b, caller)) }
