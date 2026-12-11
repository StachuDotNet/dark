/// Compiles a `DB.query` filter lambda to a SQL WHERE fragment over a `data` column that
/// holds each row as JSON (`Stdlib.Json`'s serializer), by running its instructions
/// symbolically: the lambda's parameter is the row, everything else is a known value.
module LibExecution.RTQueryCompiler

open Prelude

module RT = RuntimeTypes
module PT = ProgramTypes

type CompiledQuery =
  {
    sql : string
    /// Bound as @p1, @p2, ...
    paramValues : List<RT.Dval>
  }

type private SqlSpec =
  | BinOp of string
  | Function of string
  | Callback2 of (string -> string -> string)

/// What each queryable builtin is in SQL, by builtin name.
let private sqlSpecs : Map<string, SqlSpec> =
  Map
    [ "equals", BinOp "="
      "notEquals", BinOp "<>"
      "add", BinOp "+"
      "subtract", BinOp "-"
      "multiply", BinOp "*"
      "divide", BinOp "/"
      "modulo", BinOp "%"
      "greaterThan", BinOp ">"
      "greaterThanOrEqualTo", BinOp ">="
      "lessThan", BinOp "<"
      "lessThanOrEqualTo", BinOp "<="
      "boolNot", Function "NOT"
      "power", Function "POWER"
      "stringReplaceAll", Function "replace"
      "stringToUppercase", Function "upper"
      "stringToLowercase", Function "lower"
      "stringTrim", Function "trim"
      "stringTrimStart", Function "ltrim"
      "stringTrimEnd", Function "rtrim"
      "stringContains", Callback2(fun s search -> $"(INSTR({s}, {search}) > 0)") ]

type private Sym =
  | Row
  | Field of path : List<string>
  | Lit of RT.Dval
  | And of Sym * Sym
  | Or of Sym * Sym
  | Call of SqlSpec * List<Sym>
  /// Can't be compiled; only an error if it is used.
  | Unknown of reason : string

exception private Refused of string

let private refuse reason = raise (Refused reason)

let private maxInlineDepth = 10


let private fnLabel (named : RT.ApplicableNamedFn) : string =
  match named.name with
  | RT.FQFnName.Builtin b -> b.name
  | RT.FQFnName.TraitMethod m -> m.method_
  | RT.FQFnName.Package(RT.Hash h) -> named.approvalName |> Option.defaultValue h

let private sqlSpecOf (name : RT.FQFnName.FQFnName) : Option<SqlSpec> =
  match name with
  | RT.FQFnName.Builtin b -> Map.tryFind b.name sqlSpecs
  | RT.FQFnName.TraitMethod { trait_ = RT.Hash traitHash; method_ = m } ->
    NumericTraits.tryInfix traitHash m
    |> Option.bind (fun op -> Map.tryFind (PT.InfixFnName.toBuiltinName op) sqlSpecs)
  | RT.FQFnName.Package _ -> None

let private lookupValue
  (exeState : RT.ExecutionState)
  (name : RT.FQValueName.FQValueName)
  : Option<RT.Dval> =
  match name with
  | RT.FQValueName.Builtin b ->
    match exeState.values.builtIn.TryGetValue b with
    | true, v -> Some v.body
    | false, _ -> None
  | RT.FQValueName.Package id -> exeState.values.package id |> Option.map _.body


/// Runs a call whose args are all known, at compile time.
let private fold
  (exeState : RT.ExecutionState)
  (named : RT.ApplicableNamedFn)
  (args : NEList<RT.Dval>)
  : RT.Dval =
  let result =
    try
      (exeState.callApplicable exeState exeState.access (RT.AppNamedFn named) args)
        .Result
      |> Some
    with _ ->
      None
  match result with
  | Some(Ok dv) -> dv
  | _ -> refuse $"{fnLabel named} failed while compiling the query"


let rec private run
  (exeState : RT.ExecutionState)
  (resolvedValues : Map<RT.FQValueName.FQValueName, RT.Dval>)
  (depth : int)
  (regs : Map<RT.Register, Sym>)
  (instrs : RT.Instruction[])
  (ip : int)
  : Map<RT.Register, Sym> =
  if ip >= instrs.Length then
    regs
  else
    let get reg =
      Map.tryFind reg regs
      |> Option.defaultValue (Unknown $"register {reg} is unset")
    let literal reg =
      match get reg with
      | Lit dv -> dv
      | _ -> refuse "Only known values can be built inside a query"
    let goto regs ip = run exeState resolvedValues depth regs instrs ip
    let next regs = goto regs (ip + 1)
    let set reg v = next (Map.add reg v regs)

    let rec bindLet (regs : Map<RT.Register, Sym>) (v : Sym) (pat : RT.LetPattern) =
      match pat, v with
      | RT.LPVariable(reg, _), _ -> Map.add reg v regs
      | RT.LPWildcard, _
      | RT.LPUnit, _ -> regs
      | RT.LPTuple(first, second, rest), Lit(RT.DTuple(v1, v2, vRest)) when
        List.length rest = List.length vRest
        ->
        List.zip (first :: second :: rest) (v1 :: v2 :: vRest)
        |> List.fold (fun regs (p, dv) -> bindLet regs (Lit dv) p) regs
      | RT.LPTuple _, _ -> refuse "Tuple patterns need a known tuple in a query"

    match instrs[ip] with
    | RT.LoadVal(reg, dv) -> set reg (Lit dv)
    | RT.CopyVal(copyTo, copyFrom) -> set copyTo (get copyFrom)

    | RT.LoadValue(reg, name) ->
      match Map.tryFind name resolvedValues with
      | Some dv -> set reg (Lit dv)
      | None ->
        match lookupValue exeState name with
        | Some dv -> set reg (Lit dv)
        | None -> refuse $"Value {name} could not be found"

    | RT.GetRecordField(target, recordReg, field) ->
      match get recordReg with
      | Row -> set target (Field [ field ])
      | Field path -> set target (Field(path @ [ field ]))
      | Lit(RT.DRecord(_, _, _, fields)) ->
        match RT.RecordFields.tryFind field fields with
        | Some v -> set target (Lit v)
        | None -> set target (Unknown $"the record has no field {field}")
      | _ -> set target (Unknown $"field {field} of a value that is not a record")

    | RT.And(createTo, operand, skipRhs) ->
      match skipRhs, get operand with
      | Some skip, Lit(RT.DBool false) ->
        goto (Map.add createTo (Lit(RT.DBool false)) regs) (ip + skip + 1)
      | Some _, v -> set createTo v
      | None, rhs ->
        match get createTo, rhs with
        | Lit(RT.DBool true), v
        | v, Lit(RT.DBool true) -> set createTo v
        | _, Lit(RT.DBool false) -> set createTo rhs
        | lhs, rhs -> set createTo (And(lhs, rhs))

    | RT.Or(createTo, operand, skipRhs) ->
      match skipRhs, get operand with
      | Some skip, Lit(RT.DBool true) ->
        goto (Map.add createTo (Lit(RT.DBool true)) regs) (ip + skip + 1)
      | Some _, v -> set createTo v
      | None, rhs ->
        match get createTo, rhs with
        | Lit(RT.DBool false), v
        | v, Lit(RT.DBool false) -> set createTo v
        | _, Lit(RT.DBool true) -> set createTo rhs
        | lhs, rhs -> set createTo (Or(lhs, rhs))

    | RT.JumpBy n -> goto regs (ip + n + 1)
    | RT.JumpByIfFalse(n, cond) ->
      match get cond with
      | Lit(RT.DBool false) -> goto regs (ip + n + 1)
      | Lit(RT.DBool true) -> next regs
      | _ -> refuse "An `if` on a row field is not supported in a query"

    | RT.CheckLetPatternAndExtractVars(valueReg, pat) ->
      next (bindLet regs (get valueReg) pat)

    | RT.CreateString(createTo, segments) ->
      segments
      |> List.map (fun seg ->
        match seg with
        | RT.Text text -> text
        | RT.Interpolated reg ->
          match get reg with
          | Lit(RT.DString s) -> s
          | _ -> refuse "Only known Strings can be interpolated in a query")
      |> String.concat ""
      |> RT.DString
      |> Lit
      |> set createTo

    | RT.CreateRecord(createTo, typeName, _, fields) ->
      let fields = fields |> List.map (fun (name, reg) -> (name, literal reg))
      set
        createTo
        (Lit(RT.DRecord(typeName, typeName, [], RT.RecordFields.ofList fields)))

    | RT.CreateEnum(createTo, typeName, _, caseName, fields) ->
      let fields = fields |> List.map literal
      set createTo (Lit(RT.DEnum(typeName, typeName, [], caseName, fields)))

    | RT.Apply(createTo, fnReg, typeArgs, argRegs) ->
      match get fnReg with
      | Lit(RT.DApplicable(RT.AppNamedFn named)) ->
        let named =
          if List.isEmpty typeArgs then named else { named with typeArgs = typeArgs }
        let newArgs = NEList.map get argRegs
        let args = (named.argsSoFar |> List.map Lit) @ NEList.toList newArgs
        let known =
          newArgs
          |> NEList.filterMap (fun a ->
            match a with
            | Lit dv -> Some dv
            | _ -> None)
        match known with
        | first :: rest when List.length known = NEList.length newArgs ->
          set createTo (Lit(fold exeState named (NEList.ofList first rest)))
        | _ ->
          match sqlSpecOf named.name with
          | Some spec -> set createTo (Call(spec, args))
          | None ->
            match named.name with
            | RT.FQFnName.Package id ->
              set createTo (inlineFn exeState resolvedValues depth named id args)
            | _ -> refuse $"{fnLabel named} is not supported in a query"
      | _ -> refuse "Only named functions can be called in a query"

    | RT.CheckIfFirstExprIsUnit _
    | RT.TraceExpr _ -> next regs

    | RT.CreateLambda _ -> refuse "Lambdas are not supported inside a query"
    | RT.CreateTuple _
    | RT.CreateList _
    | RT.CreateDict _ ->
      refuse "Tuples, lists and dicts are not supported in a query"
    | RT.CloneRecordWithUpdates _ ->
      refuse "Record updates are not supported in a query"
    | RT.Unwrap _ -> refuse "`?` is not supported in a query"
    | RT.CheckMatchPatternAndExtractVars _
    | RT.MatchUnmatched _ -> refuse "`match` is not supported in a query"
    | RT.RaiseNRE(names, _) ->
      refuse $"""{String.concat "." names} could not be found"""
    | RT.VarNotFound(_, name) -> refuse $"There is no variable named {name}"

and private inlineFn
  (exeState : RT.ExecutionState)
  (resolvedValues : Map<RT.FQValueName.FQValueName, RT.Dval>)
  (depth : int)
  (named : RT.ApplicableNamedFn)
  (id : RT.FQFnName.Package)
  (args : List<Sym>)
  : Sym =
  match exeState.fns.package id with
  | None -> refuse $"{fnLabel named} could not be found"
  | Some fn ->
    if depth >= maxInlineDepth then
      refuse $"{fnLabel named} calls too deep to compile into a query"
    if NEList.length fn.parameters <> List.length args then
      refuse $"{fnLabel named} must be called with all its arguments in a query"
    let regs = args |> List.indexed |> Map.ofList
    let regs =
      run
        exeState
        resolvedValues
        (depth + 1)
        regs
        (Array.ofList fn.body.instructions)
        0
    Map.tryFind fn.body.resultIn regs
    |> Option.defaultValue (Unknown $"{fnLabel named} returned nothing")


let private fieldType
  (types : RT.Types)
  (rowType : RT.TypeReference)
  (path : List<string>)
  : Option<RT.TypeReference> =
  let rec go typ path =
    match path, RT.TypeReference.unwrapAlias types typ with
    | [], typ -> Some typ
    | name :: rest, RT.TCustomType({ resolved = Ok typeName }, typeArgs) ->
      match RT.Types.find types typeName with
      | Some({ definition = RT.TypeDeclaration.Record fields } as decl) ->
        fields
        |> NEList.toList
        |> List.tryFind (fun f -> f.name = name)
        |> Option.bind (fun f ->
          go (RT.Types.substitute decl.typeParams typeArgs f.typ) rest)
      | _ -> None
    | _ -> None
  go rowType path

let private jsonPath (path : List<string>) : string =
  let encode (field : string) =
    System.Text.Json.JsonEncodedText
      .Encode(
        field,
        System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
      )
      .ToString()
  let p =
    "$" + (path |> List.map (fun f -> ".\"" + encode f + "\"") |> String.concat "")
  p.Replace("'", "''")

/// SQL for `sym`, with its params appended (in reverse) to `ps`.
let rec private toSql
  (types : RT.Types)
  (rowType : RT.TypeReference)
  (ps : List<RT.Dval>)
  (sym : Sym)
  : string * List<RT.Dval> =
  let param dv =
    let ps = dv :: ps
    ($"@p{List.length ps}", ps)
  match sym with
  | Row -> refuse "A query can't use the whole row; use its fields"
  | Field path ->
    if Option.isNone (fieldType types rowType path) then
      refuse $"""The row has no field {String.concat "." path}"""
    ($"json_extract(data, '{jsonPath path}')", ps)
  | Lit dv ->
    match dv with
    | RT.DBool b -> ((if b then "1" else "0"), ps)
    | RT.DInt64 n -> (string n, ps)
    | RT.DFloat64 f when System.Double.IsFinite f -> (f.ToString("R"), ps)
    | RT.DString _
    | RT.DDateTime _
    | RT.DUuid _ -> param dv
    | RT.DChar c -> param (RT.DString c)
    | RT.DRecord _
    | RT.DEnum _ ->
      let (p, ps) = param dv
      ($"json({p})", ps)
    | RT.DInt8 _
    | RT.DUInt8 _
    | RT.DInt16 _
    | RT.DUInt16 _
    | RT.DInt32 _
    | RT.DUInt32 _
    | RT.DUInt64 _
    | RT.DInt128 _
    | RT.DUInt128 _
    | RT.DBigInt _ ->
      refuse
        "Only Int64 integers can be used in a query; use Int64 for fields you filter on"
    | _ -> refuse "This kind of value can't be used in a query"
  | And(a, b) -> binary types rowType ps "AND" a b
  | Or(a, b) -> binary types rowType ps "OR" a b
  | Call(spec, args) ->
    match spec, args with
    | BinOp _, [ Field path; Lit actual ]
    | BinOp _, [ Lit actual; Field path ] ->
      match fieldType types rowType path with
      | Some expected ->
        match TypeChecker.unify types RT.TST.empty expected actual with
        | Ok _ -> ()
        | Error _ ->
          refuse
            $"""The value compared with field {String.concat "." path} has the wrong type"""
      | None -> ()
    | _ -> ()
    let (argsSql, ps) =
      args
      |> List.fold
        (fun (sqls, ps) arg ->
          let (sql, ps) = toSql types rowType ps arg
          (sql :: sqls, ps))
        ([], ps)
    match spec, List.rev argsSql with
    | BinOp op, [ a; b ] -> ($"({a} {op} {b})", ps)
    | Function fn, args -> ($"""{fn}({String.concat ", " args})""", ps)
    | Callback2 cb, [ a; b ] -> (cb a b, ps)
    | _ -> refuse "A function in the query has the wrong number of arguments"
  | Unknown reason -> refuse $"Can't compile this into a query: {reason}"

and private binary types rowType ps op a b =
  let (a, ps) = toSql types rowType ps a
  let (b, ps) = toSql types rowType ps b
  ($"({a} {op} {b})", ps)


let compileLambda
  (exeState : RT.ExecutionState)
  (rowType : RT.TypeReference)
  (lambda : RT.LambdaImpl)
  (closed : List<RT.Register * RT.Dval>)
  (resolvedValues : Map<RT.FQValueName.FQValueName, RT.Dval>)
  : Result<CompiledQuery, string> =
  try
    let regs =
      match lambda.patterns with
      | [ RT.LPVariable(reg, _) ] -> Map [ reg, Row ]
      | [ RT.LPWildcard ] -> Map.empty
      | _ -> refuse "A query takes a lambda with one parameter, the row"
    let regs =
      closed |> List.fold (fun regs (reg, dv) -> Map.add reg (Lit dv) regs) regs
    let regs =
      run
        exeState
        resolvedValues
        0
        regs
        (Array.ofList lambda.instructions.instructions)
        0
    let result =
      Map.tryFind lambda.instructions.resultIn regs
      |> Option.defaultValue (Unknown "the lambda returned nothing")
    match result with
    | Lit(RT.DBool _)
    | Field _
    | And _
    | Or _
    | Call _
    | Unknown _ -> ()
    | Row
    | Lit _ -> refuse "A query lambda must return a Bool"
    let (sql, ps) = toSql exeState.types rowType [] result
    Ok { sql = sql; paramValues = List.rev ps }
  with Refused reason ->
    Error reason


let lambdaImpl (lambda : RT.ApplicableLambda) : Result<RT.LambdaImpl, string> =
  match lambda.impl with
  | RT.HasCode impl -> Ok impl
  | RT.NoCode ->
    Error "This lambda was loaded from storage and has no code to query with"

/// The package and builtin values the lambda's own instructions load.
let resolveLoadValues
  (exeState : RT.ExecutionState)
  (lambda : RT.LambdaImpl)
  : Map<RT.FQValueName.FQValueName, RT.Dval> =
  lambda.instructions.instructions
  |> List.choose (fun instr ->
    match instr with
    | RT.LoadValue(_, name) ->
      lookupValue exeState name |> Option.map (fun dv -> (name, dv))
    | _ -> None)
  |> Map.ofList

/// What a `DB.query`-style builtin calls with the filter it was given.
let compileApplicable
  (exeState : RT.ExecutionState)
  (rowType : RT.TypeReference)
  (lambda : RT.ApplicableLambda)
  : Result<CompiledQuery, string> =
  lambdaImpl lambda
  |> Result.bind (fun impl ->
    compileLambda
      exeState
      rowType
      impl
      (RT.Captures.toList lambda.closedRegisters)
      (resolveLoadValues exeState impl))
