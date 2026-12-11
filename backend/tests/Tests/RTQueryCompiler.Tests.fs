module Tests.RTQueryCompiler

open Expecto
open Prelude
open TestUtils.TestUtils

module RT = LibExecution.RuntimeTypes
module QC = LibExecution.RTQueryCompiler

let private custom (hash : string) =
  RT.TCustomType(RT.NameResolution.ok (RT.FQTypeName.fqPackage hash), [])

let private record (hash : string) (fields : List<string * RT.TypeReference>) =
  let fields =
    fields
    |> List.map (fun (name, typ) ->
      ({ name = name; typ = typ } : RT.TypeDeclaration.RecordField))
  ({ hash = RT.Hash hash
     declaration =
       { typeParams = []
         definition =
           RT.TypeDeclaration.Record(NEList.ofList fields.Head fields.Tail) } }
  : RT.PackageType.PackageType)

let private testTypes =
  Map
    [ RT.Hash "qcAddress", record "qcAddress" [ "city", RT.TString ]
      RT.Hash "qcPerson",
      record
        "qcPerson"
        [ "name", RT.TString
          "age", RT.TInt64
          "small", RT.TInt8
          "active", RT.TBool
          "address", custom "qcAddress" ] ]

let private rowType = custom "qcPerson"

let private state () =
  let s = executionStateFor pmPT false
  { s with
      types =
        RT.Types.ofPackage (fun h ->
          Map.tryFind h testTypes |> Option.orElseWith (fun () -> s.types.package h)) }

let private compile
  (code : string)
  : System.Threading.Tasks.Task<Result<QC.CompiledQuery, string>> =
  task {
    match! evalDarkExpr code with
    | Ok(RT.DApplicable(RT.AppLambda lambda)) ->
      return QC.compileApplicable (state ()) rowType lambda
    | other -> return failtest $"not a lambda: {other}"
  }

let private t (code : string) (sql : string) (paramValues : List<RT.Dval>) =
  testTask code {
    let! actual = compile code
    Expect.equal
      actual
      (Ok { QC.CompiledQuery.sql = sql; QC.CompiledQuery.paramValues = paramValues })
      ""
  }

let private tRefused (code : string) (reason : string) =
  testTask code {
    match! compile code with
    | Ok(q : QC.CompiledQuery) -> failtest $"compiled to {q.sql}"
    | Error e -> Expect.stringContains e reason ""
  }

let private name = "json_extract(data, '$.\"name\"')"
let private age = "json_extract(data, '$.\"age\"')"

let tests =
  testList
    "RTQueryCompiler"
    [ t "fun row -> row.name == \"Ann\"" $"({name} = @p1)" [ RT.DString "Ann" ]
      t "fun row -> row.age == 30" $"({age} = 30)" []
      t
        "fun row -> row.address.city == \"Oslo\""
        "(json_extract(data, '$.\"address\".\"city\"') = @p1)"
        [ RT.DString "Oslo" ]
      t
        "fun row -> row.age == 30 && row.name == \"Ann\""
        $"(({age} = 30) AND ({name} = @p1))"
        [ RT.DString "Ann" ]
      t
        "fun row -> row.name == \"Ann\" || row.name == \"Bo\""
        $"(({name} = @p1) OR ({name} = @p2))"
        [ RT.DString "Ann"; RT.DString "Bo" ]
      t
        "fun row -> Stdlib.Bool.not(row.active)"
        "NOT(json_extract(data, '$.\"active\"'))"
        []
      t "fun row -> !(row.age == 30)" $"NOT(({age} = 30))" []
      t "fun row -> row.age < 30" $"({age} < 30)" []
      t "fun row -> row.age >= 18" $"({age} >= 18)" []
      t
        "fun row -> Stdlib.String.contains(row.name, \"nn\")"
        $"(INSTR({name}, @p1) > 0)"
        [ RT.DString "nn" ]
      t
        "fun row -> Stdlib.String.toUppercase(row.name) == \"ANN\""
        $"(upper({name}) = @p1)"
        [ RT.DString "ANN" ]
      t
        "let wanted = \"Ann\"\nfun row -> row.name == wanted"
        $"({name} = @p1)"
        [ RT.DString "Ann" ]
      t
        "fun row -> row.name == Stdlib.String.toUppercase(\"ann\")"
        $"({name} = @p1)"
        [ RT.DString "ANN" ]
      t "fun row -> row.age == 20 + 10" $"({age} = 30)" []
      t "fun row -> false && row.age == 30" "0" []
      tRefused "fun row -> Stdlib.String.length(row.name) == 3" "not supported"
      tRefused "fun row -> row.small == 5s8" "Only Int64"
      tRefused "fun row -> row.age == \"thirty\"" "wrong type"
      tRefused "fun row -> row.height == 3" "no field height" ]
