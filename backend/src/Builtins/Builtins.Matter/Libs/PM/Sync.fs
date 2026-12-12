/// The sync store calls (`Darklang.Sync.Store`): what changed, what the store holds, what it holds
/// where something arrives, applying what another store sent, and trimming the journal. The SQL is
/// `LibDB.SyncStore`; this is the typed edge, by hand both ways.
module Builtins.Matter.Libs.PM.Sync

open Prelude
open LibExecution.RuntimeTypes
open LibExecution.Effects
open LibExecution.Builtin.Shortcuts

module Dval = LibExecution.Dval
module NR = LibExecution.RuntimeTypes.NameResolution
module S = LibDB.SyncStore
module Detect = LibDB.ScmDetect
module Refs = LibExecution.PackageRefs.Type.Sync
module ScmRefs = LibExecution.PackageRefs.Type.SCM
module PT = LibExecution.ProgramTypes
module Hashing = LibSerialization.Hashing.Hashing


let private tn (f : unit -> string) = FQTypeName.fqPackage (f ())
let private kt (f : unit -> string) : KnownType = KTCustomType(tn f, [])
let private tref (f : unit -> string) : TypeReference = TCustomType(NR.ok (tn f), [])

let private record (f : unit -> string) (fields : List<string * Dval>) : Dval =
  let name = tn f
  DRecord(name, name, [], RecordFields.ofList fields)

let private field (fields : RecordFields) (name : string) : Dval =
  match RecordFields.tryFind name fields with
  | Some v -> v
  | None -> Exception.raiseInternal "missing field" [ "field", name ]

let private str (fields : RecordFields) (name : string) : string =
  match field fields name with
  | DString s -> s
  | other ->
    Exception.raiseInternal "expected a String" [ "field", name; "got", other ]

let private int (fields : RecordFields) (name : string) : int64 =
  match field fields name with
  | DInt64 n -> n
  | other ->
    Exception.raiseInternal "expected an Int64" [ "field", name; "got", other ]

let private bool (fields : RecordFields) (name : string) : bool =
  match field fields name with
  | DBool b -> b
  | other ->
    Exception.raiseInternal "expected a Bool" [ "field", name; "got", other ]

let private strOpt (fields : RecordFields) (name : string) : Option<string> =
  match field fields name with
  | DEnum(_, _, _, "Some", [ DString s ]) -> Some s
  | DEnum(_, _, _, "None", []) -> None
  | other ->
    Exception.raiseInternal "expected an Option" [ "field", name; "got", other ]

let private fieldsOf (what : string) (d : Dval) : RecordFields =
  match d with
  | DRecord(_, _, _, f) -> f
  | other -> Exception.raiseInternal $"expected a {what}" [ "got", other ]

let private listOf (f : Dval -> 'a) (d : Dval) : List<'a> =
  match d with
  | DList(_, Items items) -> List.map f items
  | other -> Exception.raiseInternal "expected a List" [ "got", other ]

let private listIn
  (fields : RecordFields)
  (name : string)
  (f : Dval -> 'a)
  : List<'a> =
  listOf f (field fields name)

let private optStr (v : Option<string>) : Dval =
  Dval.option KTString (Option.map DString v)

let private dlist (f : unit -> string) (items : List<Dval>) : Dval =
  Dval.list (kt f) items

let private strings (items : List<string>) : Dval =
  items |> List.map DString |> Dval.list KTString


// --- to Dark ---------------------------------------------------------------------------------

let private cursorToDT (c : S.Cursor) : Dval =
  record Refs.cursor [ "journal", DInt64 c.journal ]

let private entryToDT (e : S.Entry) : Dval =
  record
    Refs.entry
    [ "id", DString e.id
      "at", DInt64 e.at
      "kind", DString e.kind
      "key", DString e.key
      "branch", DString e.branch
      "op", DString e.op
      "commitHash", optStr e.commitHash
      "name", optStr e.name
      "mergedAt", optStr e.mergedAt
      "archivedAt", optStr e.archivedAt ]

let private namingToDT (n : S.Naming) : Dval =
  record
    Refs.naming
    [ "owner", DString n.owner
      "modules", DString n.modules
      "name", DString n.name
      "kind", DString n.kind
      "hash", DString n.hash
      "previous", optStr n.previous
      "renamedTo", DString n.renamedTo ]

let private opToDT (o : S.Op) : Dval =
  record
    Refs.op
    [ "id", DString o.id
      "branch", DString o.branch
      "authoredOn", DString o.authoredOn
      "blob", DString o.blob
      "kind", DString o.kind
      "commitHash", optStr o.commitHash
      "source", DString o.source
      "originTs", DString o.originTs
      "namings", o.namings |> List.map namingToDT |> dlist Refs.naming ]

let private commitToDT (c : S.Commit) : Dval =
  record
    Refs.commit
    [ "hash", DString c.hash
      "branch", DString c.branch
      "message", DString c.message
      "originTs", DString c.originTs
      "createdAt", DString c.createdAt
      "parent", DString c.parent
      "housekeeping", DBool c.housekeeping ]

let private branchToDT (b : S.Branch) : Dval =
  record
    Refs.branch
    [ "id", DString b.id
      "name", DString b.name
      "parent", DString b.parent
      "createdAt", DString b.createdAt ]

let private nameBaseToDT (b : S.NameBase) : Dval =
  record
    Refs.nameBase
    [ "branch", DString b.branch
      "owner", DString b.owner
      "modules", DString b.modules
      "name", DString b.name
      "baseHash", DString b.baseHash ]

let private blobToDT (b : S.Blob) : Dval =
  record
    Refs.blob
    [ "hash", DString b.hash; "length", DInt64 b.length; "bytes", DString b.bytes ]

let private changesToDT (c : S.Changes) : Dval =
  record
    Refs.changes
    [ "from", DString c.from
      "upTo", cursorToDT c.upTo
      "more", DBool c.more
      "entries", c.entries |> List.map entryToDT |> dlist Refs.entry
      "ops", c.ops |> List.map opToDT |> dlist Refs.op
      "commits", c.commits |> List.map commitToDT |> dlist Refs.commit
      "branches", c.branches |> List.map branchToDT |> dlist Refs.branch
      "bases", c.bases |> List.map nameBaseToDT |> dlist Refs.nameBase
      "blobs", c.blobs |> List.map blobToDT |> dlist Refs.blob ]

let private holdingsToDT (h : S.Holdings) : Dval =
  record
    Refs.holdings
    [ "ops",
      h.ops
      |> List.map (fun o ->
        record
          Refs.opKey
          [ "id", DString o.id
            "branch", DString o.branch
            "commitHash", optStr o.commitHash ])
      |> dlist Refs.opKey
      "commits",
      h.commits
      |> List.map (fun c ->
        record Refs.commitKey [ "hash", DString c.hash; "branch", DString c.branch ])
      |> dlist Refs.commitKey
      "branches",
      h.branches
      |> List.map (fun b ->
        record
          Refs.branchState
          [ "id", DString b.id
            "name", DString b.name
            "mergedAt", optStr b.mergedAt
            "archivedAt", optStr b.archivedAt ])
      |> dlist Refs.branchState
      "blobs", strings h.blobs
      "entries", strings h.entries ]

let private heldToDT (h : S.Held) : Dval =
  record
    Refs.held
    [ "hash", DString h.hash
      "originTs", DString h.originTs
      "previous", optStr h.previous
      "kind", DString h.kind ]

let private incomingToDT (i : S.Incoming) : Dval =
  record
    Refs.incoming
    [ "branch", DString i.branch
      "naming", namingToDT i.naming
      "originTs", DString i.originTs
      "held", Dval.option (kt Refs.held) (Option.map heldToDT i.held) ]

let private candidateToDT (c : Detect.Candidate) : Dval =
  record
    ScmRefs.candidate
    [ "side", DString c.side
      "hash", DString c.hash
      "removed", DBool c.removed
      "text", DString c.text
      "originTs", DString c.originTs
      "author", DString c.author ]

let private conflictToDT (c : Detect.Conflict) : Dval =
  record
    ScmRefs.conflict
    [ "id", DString c.id
      "owner", DString c.owner
      "modules", DString c.modules
      "name", DString c.name
      "itemType", DString c.itemType
      "part", DString c.part
      "kind", DString c.kind
      "candidates", c.candidates |> List.map candidateToDT |> dlist ScmRefs.candidate
      "autoResolvedTo", DString c.autoResolvedTo
      "reason", DString c.reason
      "status", DString c.status
      "resolvedBy", DString c.resolvedBy ]

let private appliedToDT (a : S.Applied) : Dval =
  record
    Refs.applied
    [ "ops", DInt64 a.ops
      "dropped", DInt64 a.dropped
      "committed", DInt64 a.committed
      "commits", DInt64 a.commits
      "branches", DInt64 a.branches
      "blobs", DInt64 a.blobs
      "entries", DInt64 a.entries
      "settled", DInt64 a.settled
      "waiting", DInt64 a.waiting
      "conflicts", a.conflicts |> List.map conflictToDT |> dlist ScmRefs.conflict
      "cursor", cursorToDT a.cursor ]

let private failureToDT (e : Option<S.Failure>) : Dval =
  let name = tn Refs.failure
  match e with
  | None -> DEnum(name, name, [], "NotTrusted", [])
  | Some S.Busy -> DEnum(name, name, [], "Busy", [])
  | Some(S.Failed message) -> DEnum(name, name, [], "Failed", [ DString message ])

/// <param f>'s answer on this process's store, as a Result. Only the trusted CLI may send the store
/// away or rewrite it from what arrived. The store's identity is settled first: a copy takes a new
/// one.
let private onStore
  (state : ExecutionState)
  (ok : KnownType)
  (f : string -> Result<Dval, S.Failure>)
  : Dval =
  let answer =
    if not state.canManagePolicies then
      Error None
    else
      S.guard (fun () ->
        LibDB.Config.ensureInstance ()
        f LibDB.Sqlite.currentDbPath)
      |> Result.bind (fun r -> r)
      |> Result.mapError Some
  match answer with
  | Ok v -> Dval.resultOk ok (kt Refs.failure) v
  | Error e -> Dval.resultError ok (kt Refs.failure) (failureToDT e)

let private answers (t : TypeReference) : TypeReference =
  TypeReference.result t (tref Refs.failure)


// --- from Dark -------------------------------------------------------------------------------

let private cursorFromDT (d : Dval) : S.Cursor =
  let f = fieldsOf "Cursor" d
  { journal = int f "journal" }

let private entryFromDT (d : Dval) : S.Entry =
  let f = fieldsOf "Entry" d
  { id = str f "id"
    at = int f "at"
    kind = str f "kind"
    key = str f "key"
    branch = str f "branch"
    op = str f "op"
    commitHash = strOpt f "commitHash"
    name = strOpt f "name"
    mergedAt = strOpt f "mergedAt"
    archivedAt = strOpt f "archivedAt" }

let private namingFromDT (d : Dval) : S.Naming =
  let f = fieldsOf "Naming" d
  { owner = str f "owner"
    modules = str f "modules"
    name = str f "name"
    kind = str f "kind"
    hash = str f "hash"
    previous = strOpt f "previous"
    renamedTo = str f "renamedTo" }

let private opFromDT (d : Dval) : S.Op =
  let f = fieldsOf "Op" d
  { id = str f "id"
    branch = str f "branch"
    authoredOn = str f "authoredOn"
    blob = str f "blob"
    kind = str f "kind"
    commitHash = strOpt f "commitHash"
    source = str f "source"
    originTs = str f "originTs"
    namings = listIn f "namings" namingFromDT }

let private commitFromDT (d : Dval) : S.Commit =
  let f = fieldsOf "Commit" d
  { hash = str f "hash"
    branch = str f "branch"
    message = str f "message"
    originTs = str f "originTs"
    createdAt = str f "createdAt"
    parent = str f "parent"
    housekeeping = bool f "housekeeping" }

let private branchFromDT (d : Dval) : S.Branch =
  let f = fieldsOf "Branch" d
  { id = str f "id"
    name = str f "name"
    parent = str f "parent"
    createdAt = str f "createdAt" }

let private nameBaseFromDT (d : Dval) : S.NameBase =
  let f = fieldsOf "NameBase" d
  { branch = str f "branch"
    owner = str f "owner"
    modules = str f "modules"
    name = str f "name"
    baseHash = str f "baseHash" }

let private blobFromDT (d : Dval) : S.Blob =
  let f = fieldsOf "Blob" d
  { hash = str f "hash"; length = int f "length"; bytes = str f "bytes" }

let private changesFromDT (d : Dval) : S.Changes =
  let f = fieldsOf "Changes" d
  { from = str f "from"
    upTo = cursorFromDT (field f "upTo")
    more = bool f "more"
    entries = listIn f "entries" entryFromDT
    ops = listIn f "ops" opFromDT
    commits = listIn f "commits" commitFromDT
    branches = listIn f "branches" branchFromDT
    bases = listIn f "bases" nameBaseFromDT
    blobs = listIn f "blobs" blobFromDT }

let private stringFromDT (d : Dval) : string =
  match d with
  | DString s -> s
  | other -> Exception.raiseInternal "expected a String" [ "got", other ]

let private holdingsFromDT (d : Dval) : S.Holdings =
  let f = fieldsOf "Holdings" d
  { ops =
      listIn f "ops" (fun d ->
        let o = fieldsOf "OpKey" d
        { S.OpKey.id = str o "id"
          branch = str o "branch"
          commitHash = strOpt o "commitHash" })
    commits =
      listIn f "commits" (fun d ->
        let c = fieldsOf "CommitKey" d
        { S.CommitKey.hash = str c "hash"; branch = str c "branch" })
    branches =
      listIn f "branches" (fun d ->
        let b = fieldsOf "BranchState" d
        { S.BranchState.id = str b "id"
          name = str b "name"
          mergedAt = strOpt b "mergedAt"
          archivedAt = strOpt b "archivedAt" })
    blobs = listIn f "blobs" stringFromDT
    entries = listIn f "entries" stringFromDT }

let private candidateFromDT (d : Dval) : Detect.Candidate =
  let f = fieldsOf "Candidate" d
  { side = str f "side"
    hash = str f "hash"
    removed = bool f "removed"
    text = str f "text"
    originTs = str f "originTs"
    author = str f "author" }

let private conflictFromDT (d : Dval) : Detect.Conflict =
  let f = fieldsOf "Conflict" d
  { id = str f "id"
    owner = str f "owner"
    modules = str f "modules"
    name = str f "name"
    itemType = str f "itemType"
    part = str f "part"
    kind = str f "kind"
    candidates = listIn f "candidates" candidateFromDT
    autoResolvedTo = str f "autoResolvedTo"
    reason = str f "reason"
    status = str f "status"
    resolvedBy = str f "resolvedBy" }

let private foundFromDT (d : Dval) : S.Found =
  let f = fieldsOf "Found" d
  { branch = str f "branch"; conflict = conflictFromDT (field f "conflict") }

let private contactFromDT (d : Dval) : S.Contact =
  match d with
  | DEnum(_, _, _, "First", []) -> S.First
  | DEnum(_, _, _, "Again", []) -> S.Again
  | other -> Exception.raiseInternal "expected a Contact" [ "got", other ]


/// What this build writes ops in and how it hashes content. Two stores exchange ops only when both
/// agree. `hashes` is a fingerprint: the hashes of one fixed value and one fixed op, so any change to
/// how content or ops hash changes it.
let private formats () : Dval =
  let value : PT.PackageValue.PackageValue =
    { hash = PT.Hash ""
      description = ""
      typ = Some PT.TInt64
      body = PT.EInt64(0UL, 7L) }
  let op =
    PT.PackageOp.Unbind({ owner = "Sync"; modules = []; name = "probe" }, None)
  let (PT.Hash v) = Hashing.computeValueHash Hashing.Normal value
  let (PT.Hash o) = Hashing.computeOpHash op
  let (PT.Hash both) = Hashing.hashText (v + o)
  record
    Refs.formats
    [ "ops", DInt64(int64 LibSerialization.Binary.BaseFormat.CurrentVersion)
      "oldestOps",
      DInt64(int64 LibSerialization.Binary.BaseFormat.OldestReadableVersion)
      "hashes", DString(both.Substring(0, 16)) ]


let fns () : List<BuiltInFn> =
  [ { name = fn "syncFormats" 0
      typeParams = []
      parameters = [ Param.make "unit" TUnit "" ]
      returnType = tref Refs.formats
      description =
        "What this build writes ops in, and a fingerprint of how it hashes content."
      fn =
        (function
        | _, _, _, [| DUnit |] -> formats ()
        | _ -> incorrectArgs ())
      previewable = Pure
      callEffects = Set.empty
      deprecated = NotDeprecated }

    { name = fn "syncCursor" 0
      typeParams = []
      parameters = [ Param.make "unit" TUnit "" ]
      returnType = answers (tref Refs.cursor)
      description = "Where this store's sync journal stands now."
      fn =
        (function
        | state, _, _, [| DUnit |] ->
          onStore state (kt Refs.cursor) (fun store ->
            Ok(cursorToDT (S.cursor store)))
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead ]
      deprecated = NotDeprecated }

    { name = fn "syncChangesSince" 0
      typeParams = []
      parameters =
        [ Param.make "since" (tref Refs.cursor) ""
          Param.make "peer" TString "the store the changes go to"
          Param.make "skipDraftsFrom" (TList TString) ""
          Param.make "limit" TInt64 "most journal entries" ]
      returnType = answers (tref Refs.changes)
      description =
        "What changed in this store after a cursor, for one other store: journal entries, the "
        + "ops, commits and blobs they name."
      fn =
        (function
        | state, _, _, [| since; DString peer; DList(_, Items skip); DInt64 limit |] ->
          onStore state (kt Refs.changes) (fun store ->
            S.changesSince
              store
              (cursorFromDT since)
              peer
              (List.map stringFromDT skip)
              limit
            |> changesToDT
            |> Ok)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead ]
      deprecated = NotDeprecated }

    { name = fn "syncHoldings" 0
      typeParams = []
      parameters = [ Param.make "unit" TUnit "" ]
      returnType = answers (tref Refs.holdings)
      description =
        "What this store holds: op, commit, branch, blob and journal keys."
      fn =
        (function
        | state, _, _, [| DUnit |] ->
          onStore state (kt Refs.holdings) (fun store ->
            Ok(holdingsToDT (S.holdings store)))
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead ]
      deprecated = NotDeprecated }

    { name = fn "syncChangesFor" 0
      typeParams = []
      parameters =
        [ Param.make "have" (tref Refs.holdings) "what the other store holds"
          Param.make "skipDraftsFrom" (TList TString) "" ]
      returnType = answers (tref Refs.changes)
      description = "Everything in this store the store holding `have` lacks."
      fn =
        (function
        | state, _, _, [| have; DList(_, Items skip) |] ->
          onStore state (kt Refs.changes) (fun store ->
            S.changesFor store (holdingsFromDT have) (List.map stringFromDT skip)
            |> changesToDT
            |> Ok)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead ]
      deprecated = NotDeprecated }

    { name = fn "syncIncoming" 0
      typeParams = []
      parameters =
        [ Param.make "changes" (tref Refs.changes) ""
          Param.make "contact" (tref Refs.contact) "" ]
      returnType = answers (TList(tref Refs.incoming))
      description =
        "Each change to a name in `changes` that is new here, with what this store holds there."
      fn =
        (function
        | state, _, _, [| changes; contact |] ->
          onStore state (KTList(ValueType.Known(kt Refs.incoming))) (fun store ->
            S.incoming store (changesFromDT changes) (contactFromDT contact)
            |> List.map incomingToDT
            |> dlist Refs.incoming
            |> Ok)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead ]
      deprecated = NotDeprecated }

    { name = fn "syncApply" 0
      typeParams = []
      parameters =
        [ Param.make "changes" (tref Refs.changes) ""
          Param.make "found" (TList(tref Refs.found)) "the conflicts to record"
          Param.make "contact" (tref Refs.contact) "" ]
      returnType = answers (tref Refs.applied)
      description =
        "Apply changes another store sent, in one transaction with the fold, recording the "
        + "conflicts found in them first."
      fn =
        (function
        | state, _, _, [| changes; DList(_, Items found); contact |] ->
          onStore state (kt Refs.applied) (fun store ->
            S.apply
              store
              (changesFromDT changes)
              (List.map foundFromDT found)
              (contactFromDT contact)
            |> Result.map appliedToDT)
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead; Effect.PackageWrite ]
      deprecated = NotDeprecated }

    { name = fn "syncTrim" 0
      typeParams = []
      parameters = [ Param.make "heldByAll" TInt64 "" ]
      returnType = answers TInt64
      description =
        "Drop the journal entries up to `heldByAll` that a later entry replaced; how many went."
      fn =
        (function
        | state, _, _, [| DInt64 heldByAll |] ->
          onStore state KTInt64 (fun store -> Ok(DInt64(S.trim store heldByAll)))
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageWrite ]
      deprecated = NotDeprecated } ]


let builtins () = LibExecution.Builtin.make [] (fns ())
