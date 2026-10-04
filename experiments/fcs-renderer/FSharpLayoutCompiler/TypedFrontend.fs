/// Typed FCS front-end scaffolding (migration steps T1 + T2).
///
/// This module is ADDITIVE. It does not change any existing lowering behaviour.
/// It provides:
///   * `parseAndCheckFSharpMany` - a real type-checked project (keepAssemblyContents=true)
///     yielding `FSharpImplementationFileContents` / `FSharpExpr` typed trees.
///   * a node census over the typed corpus (risk inventory for the migration).
///   * an identity differential: the checker's resolved symbol for every `Call`
///     vs. the legacy name-based classifier's verdict for the same call site.
///
/// The `IdentityLog` hook is INERT unless enabled (env var JS_FSHARP_IDENTITY_LOG,
/// or an explicit `IdentityLog.enable()` from the --identity-diff driver).
module FSharpLayoutCompiler.TypedFrontend

open System
open System.IO
open System.Collections.Generic
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

// ---------------------------------------------------------------------------
// T2: identity log hook. Recorded from the LEGACY front-end (Program.fs) so we
// can diff its name-based verdicts against the checker's resolved symbols.
// Completely inert unless enabled.
// ---------------------------------------------------------------------------
module IdentityLog =

    [<Literal>]
    let EnvVar = "JS_FSHARP_IDENTITY_LOG"

    type Entry =
        { File: string
          StartLine: int
          StartCol: int
          EndLine: int
          EndCol: int
          FuncName: string
          LastName: string
          Resolution: string
          SemanticFacts: int }

    let private logPath = Environment.GetEnvironmentVariable EnvVar
    let private envEnabled = not (String.IsNullOrWhiteSpace logPath)

    let mutable private forced = false
    let private entries = ResizeArray<Entry>()
    let mutable private current: range voption = ValueNone

    /// Hot-path predicate: a single static bool read when disabled.
    let inline private isOn () = envEnabled || forced

    let enable () = forced <- true

    let snapshot () = List.ofSeq entries

    /// Called from the legacy expression dispatcher for every expression it lowers.
    /// Records the range of the innermost expression currently being lowered, which
    /// is the call site's range at the moment the classifier runs.
    let noteExpr (expr: obj) =
        if isOn () then
            match expr with
            | :? SynExpr as e -> current <- ValueSome e.Range
            | _ -> ()

    /// Called from `classifyFSharpCallableReference` with its verdict.
    let record (funcName: string) (lastName: string) (resolution: string) (semanticFacts: int) =
        if isOn () then
            match current with
            | ValueSome r ->
                entries.Add
                    { File = r.FileName
                      StartLine = r.StartLine
                      StartCol = r.StartColumn
                      EndLine = r.EndLine
                      EndCol = r.EndColumn
                      FuncName = funcName
                      LastName = lastName
                      Resolution = resolution
                      SemanticFacts = semanticFacts }
            | ValueNone -> ()

    let flush () =
        if envEnabled && entries.Count > 0 then
            use writer = new StreamWriter(logPath: string)
            writer.WriteLine "file\tstartLine\tstartCol\tendLine\tendCol\tfunc\tlastName\tresolution\tsemanticFacts"
            for e in entries do
                writer.WriteLine(
                    sprintf "%s\t%d\t%d\t%d\t%d\t%s\t%s\t%s\t%d"
                        e.File e.StartLine e.StartCol e.EndLine e.EndCol e.FuncName e.LastName e.Resolution e.SemanticFacts)

    // Only wire up process-exit flushing when the env var is set.
    do
        if envEnabled then
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> flush ())

// ---------------------------------------------------------------------------
// T1: typed check layer
// ---------------------------------------------------------------------------

/// PLATFORM assemblies for a corpus of BARE .fs FILES (no .fsproj on the command line): things
/// such a corpus binds against but never defines, so referencing them cannot shadow anything we
/// are compiling from source.
///
/// The legacy front-end never type-checks, so it simply ignores a type it cannot see
/// (`engine/DrawOp.fs` says `type ImageBitmap = Renderer.Types.Framebuffer`). The typed one must
/// resolve it or the whole compilation unit fails to check - so the assembly has to be on the
/// reference list. It is deliberately NOT a wildcard over the harness's output directory:
/// referencing Engine.dll while compiling engine/*.fs from source would give every corpus type
/// two definitions. Anything missing shows up as a LOUD type error naming the type.
///
/// When the corpus IS backed by projects, this list is not used at all: the reference closure is
/// derived from the projects themselves (ProjectResolve.corpusReferences), which is both exact
/// and self-maintaining.
let private platformAssemblyNames = [ "Renderer.dll" ]

let private platformAssemblyReferences () =
    let baseDir = AppContext.BaseDirectory
    platformAssemblyNames
    |> List.choose (fun name ->
        let path = Path.Combine(baseDir, name)
        if File.Exists path then Some("-r:" + path) else None)

let private isReferenceOption (o: string) =
    o.StartsWith("-r:", StringComparison.Ordinal)
    || o.StartsWith("--reference:", StringComparison.Ordinal)

/// Build project options from the same inputs the existing harness takes.
///
/// Reference resolution has two modes, chosen by what is actually on the command line:
///
///   * A corpus backed by one or more .fsproj: the references are the union of those projects'
///     MSBuild-resolved closures, minus the output assembly of every project we compile from
///     source (ProjectResolve.corpusReferences). That closure already contains the framework ref
///     pack, FSharp.Core and every package, so it REPLACES the script-derived reference set
///     rather than being appended to it - two FSharp.Core paths on one command line is its own
///     failure mode. Non-reference flags from script resolution (target profile, langversion,
///     --noframework) are kept.
///
///   * A corpus of bare .fs files: script resolution supplies the framework set, plus the
///     platform assemblies above.
let private projectOptionsFor (checker: FSharpChecker) (paths: string list) =
    let paths = paths |> List.map Path.GetFullPath
    match paths with
    | [] -> failwith "typed-frontend: no source files"
    | first :: _ ->
        let text = SourceText.ofString (File.ReadAllText first)
        let opts, diagnostics =
            checker.GetProjectOptionsFromScript(
                first,
                text,
                assumeDotNetFramework = false,
                useSdkRefs = true)
            |> Async.RunSynchronously
        for d in diagnostics do
            eprintfn "[typed-frontend] script-options: %s" d.Message
        let projectDir =
            Path.GetDirectoryName first
            |> Option.ofObj
            |> Option.defaultValue "."
        let otherOptions =
            if ProjectResolve.hasInputProjects () then
                let flags = opts.OtherOptions |> Array.filter (isReferenceOption >> not)
                let flags =
                    if flags |> Array.exists (fun o -> o = "--noframework") then flags
                    else Array.append flags [| "--noframework" |]
                let refs =
                    ProjectResolve.corpusReferences ()
                    |> List.map (fun r -> "-r:" + r)
                    |> Array.ofList
                Array.append flags refs
            else
                Array.append opts.OtherOptions (Array.ofList (platformAssemblyReferences ()))
        { opts with
            ProjectFileName = Path.Combine(projectDir, "TypedFrontend.fsproj")
            SourceFiles = Array.ofList paths
            OtherOptions = otherOptions
            UseScriptResolutionRules = false
            IsIncompleteTypeCheckEnvironment = false }

/// Type-check the corpus. FAILS LOUDLY on any type error.
/// One type-check per corpus per process: a driver that compiles several entries of the same
/// sources (repr-table, the check suites) would otherwise re-check the project for each.
let private checkedProjects = Dictionary<string, FSharpCheckProjectResults>()

let rec parseAndCheckFSharpMany (paths: string list) =
    let key = String.concat "\n" paths
    match checkedProjects.TryGetValue key with
    | true, results -> results
    | _ ->
        let results = parseAndCheckFSharpManyUncached paths
        checkedProjects[key] <- results
        results

and private parseAndCheckFSharpManyUncached (paths: string list) =
    let checker = FSharpChecker.Create(keepAssemblyContents = true)
    let opts = projectOptionsFor checker paths
    let results = checker.ParseAndCheckProject opts |> Async.RunSynchronously
    let errors =
        results.Diagnostics
        |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
    if errors.Length > 0 then
        eprintfn "[typed-frontend] %d type error(s):" errors.Length
        let shown = 60
        for d in errors |> Array.truncate shown do
            eprintfn "  %s(%d,%d): FS%04d: %s" d.FileName d.StartLine d.StartColumn d.ErrorNumber d.Message
        if errors.Length > shown then
            eprintfn "  ... %d more (set JS_FSHARP_TYPED_ALL_DIAGNOSTICS=1 for all)" (errors.Length - shown)
            if Environment.GetEnvironmentVariable "JS_FSHARP_TYPED_ALL_DIAGNOSTICS" = "1" then
                for d in errors |> Array.skip shown do
                    eprintfn "  %s(%d,%d): FS%04d: %s" d.FileName d.StartLine d.StartColumn d.ErrorNumber d.Message
        failwithf "typed-frontend: type check failed with %d error(s)" errors.Length
    results

// ---------------------------------------------------------------------------
// Typed tree traversal
// ---------------------------------------------------------------------------

/// FSharpExpr nodes are wrapped in DebugPoint; peel them off.
let rec stripDebugPoints (e: FSharpExpr) =
    match e with
    | DebugPoint(_, inner) -> stripDebugPoints inner
    | _ -> e

/// Immediate children. ImmediateSubExpressions is the general source of truth,
/// but we handle the nested-body shapes explicitly so no body is missed.
let private childrenOf (e: FSharpExpr) : FSharpExpr list =
    match e with
    | DebugPoint(_, inner) -> [ inner ]
    | ObjectExpr(_, baseCall, overrides, interfaceImpls) ->
        [ yield baseCall
          for o in overrides -> o.Body
          for (_, os) in interfaceImpls do
              for o in os -> o.Body ]
    | DecisionTree(decision, targets) ->
        [ yield decision
          for (_, target) in targets -> target ]
    | _ -> List.ofSeq e.ImmediateSubExpressions

/// Node kind name. Uses single-wildcard patterns so it is immune to
/// version-specific active-pattern arities.
let nodeKind (e: FSharpExpr) =
    match e with
    | DebugPoint _ -> "DebugPoint"
    // NOTE: in FCS both |Call| and |CallWithWitnesses| match EVERY call node;
    // CallWithWitnesses merely also surfaces the witness list, which is empty for
    // ordinary calls. Only a non-empty witness list means a real SRTP witness call.
    | CallWithWitnesses(_, _, _, _, witnesses, _) when not (List.isEmpty witnesses) -> "CallWithWitnesses"
    | Call _ -> "Call"
    | WitnessArg _ -> "WitnessArg"
    | TraitCall _ -> "TraitCall"
    | ObjectExpr _ -> "ObjectExpr"
    | ILAsm _ -> "ILAsm"
    | ILFieldGet _ -> "ILFieldGet"
    | ILFieldSet _ -> "ILFieldSet"
    | AddressOf _ -> "AddressOf"
    | AddressSet _ -> "AddressSet"
    | DecisionTree _ -> "DecisionTree"
    | DecisionTreeSuccess _ -> "DecisionTreeSuccess"
    | FastIntegerForLoop _ -> "FastIntegerForLoop"
    | WhileLoop _ -> "WhileLoop"
    | TypeLambda _ -> "TypeLambda"
    | Coerce _ -> "Coerce"
    | TypeTest _ -> "TypeTest"
    | NewObject _ -> "NewObject"
    | NewDelegate _ -> "NewDelegate"
    | NewRecord _ -> "NewRecord"
    | NewAnonRecord _ -> "NewAnonRecord"
    | AnonRecordGet _ -> "AnonRecordGet"
    | NewUnionCase _ -> "NewUnionCase"
    | NewTuple _ -> "NewTuple"
    | NewArray _ -> "NewArray"
    | TupleGet _ -> "TupleGet"
    | UnionCaseGet _ -> "UnionCaseGet"
    | UnionCaseSet _ -> "UnionCaseSet"
    | UnionCaseTag _ -> "UnionCaseTag"
    | UnionCaseTest _ -> "UnionCaseTest"
    | FSharpFieldGet _ -> "FSharpFieldGet"
    | FSharpFieldSet _ -> "FSharpFieldSet"
    | Lambda _ -> "Lambda"
    | Application _ -> "Application"
    | Let _ -> "Let"
    | LetRec _ -> "LetRec"
    | IfThenElse _ -> "IfThenElse"
    | Sequential _ -> "Sequential"
    | TryFinally _ -> "TryFinally"
    | TryWith _ -> "TryWith"
    | ValueSet _ -> "ValueSet"
    | DefaultValue _ -> "DefaultValue"
    | Const _ -> "Const"
    | Value _ -> "Value"
    | ThisValue _ -> "ThisValue"
    | BaseValue _ -> "BaseValue"
    | Quote _ -> "Quote"
    | _ -> "OTHER/UNMATCHED"

let rec private walkExpr (visit: FSharpExpr -> unit) (e: FSharpExpr) =
    visit e
    for child in childrenOf e do
        walkExpr visit child

/// The enclosing member of an expression. The typed tree contains members that do
/// not exist in the untyped AST at all - notably the auto-generated structural
/// Equals / GetHashCode / CompareTo of every record & union - so the census must
/// attribute nodes to their owner to avoid inflating the migration risk.
let rec private walkDeclOwned (visit: FSharpMemberOrFunctionOrValue option -> FSharpExpr -> unit) d =
    match d with
    | FSharpImplementationFileDeclaration.Entity(_, subDecls) ->
        for sub in subDecls do
            walkDeclOwned visit sub
    | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, _, body) ->
        walkExpr (visit (Some mfv)) body
    | FSharpImplementationFileDeclaration.InitAction e -> walkExpr (visit None) e

let private walkResultsOwned visit (results: FSharpCheckProjectResults) =
    for file in results.AssemblyContents.ImplementationFiles do
        for decl in file.Declarations do
            walkDeclOwned visit decl

let private walkResults (visit: FSharpExpr -> unit) (results: FSharpCheckProjectResults) =
    walkResultsOwned (fun _ e -> visit e) results

/// True when the enclosing member is compiler-generated (structural equality,
/// comparison, hashing, ...). Such members have no source AST counterpart, so the
/// typed front-end will simply not lower them.
let private isGenerated (owner: FSharpMemberOrFunctionOrValue option) =
    match owner with
    | Some mfv ->
        try
            mfv.IsCompilerGenerated
            || (mfv.IsMember
                && (match mfv.CompiledName with
                    | "Equals" | "GetHashCode" | "CompareTo" | "ToString" -> true
                    | _ -> false))
        with _ -> false
    | None -> false

// ---------------------------------------------------------------------------
// Node census (T1)
// ---------------------------------------------------------------------------

/// Kinds whose presence is a migration risk: they have no analogue in the
/// current untyped lowering and must be handled or fail fast.
let private riskyKinds =
    set [ "ObjectExpr"; "TraitCall"; "CallWithWitnesses"; "WitnessArg"
          "ILAsm"; "ILFieldGet"; "ILFieldSet"; "AddressOf"; "AddressSet"
          "Quote"; "OTHER/UNMATCHED" ]

let runNodeCensus (paths: string list) =
    let results = parseAndCheckFSharpMany paths
    // counts.[kind] = (nodes in real user code, nodes in compiler-generated members)
    let counts = Dictionary<string, int * int>()
    let riskySites = Dictionary<string, ResizeArray<string>>()
    let mutable total = 0
    let mutable totalGenerated = 0

    results
    |> walkResultsOwned (fun owner e ->
        total <- total + 1
        let gen = isGenerated owner
        if gen then totalGenerated <- totalGenerated + 1
        let kind = nodeKind e
        let user, generated =
            match counts.TryGetValue kind with
            | true, v -> v
            | _ -> (0, 0)
        counts[kind] <- (if gen then (user, generated + 1) else (user + 1, generated))
        // Only real user-code sites are a migration risk; generated members are not lowered.
        if riskyKinds.Contains kind && not gen then
            let sites =
                match riskySites.TryGetValue kind with
                | true, s -> s
                | _ ->
                    let s = ResizeArray<string>()
                    riskySites[kind] <- s
                    s
            let r = e.Range
            sites.Add(sprintf "%s:%d-%d" (Path.GetFileName r.FileName) r.StartLine r.EndLine))

    printfn ""
    printfn "=== typed node census ==="
    printfn "files=%d  exprNodes=%d  (userCode=%d, compilerGenerated=%d)"
        (List.length results.AssemblyContents.ImplementationFiles) total (total - totalGenerated) totalGenerated
    printfn ""
    printfn "compiler-generated members (auto Equals/GetHashCode/CompareTo of every record & union)"
    printfn "have NO counterpart in the untyped AST and will not be lowered - they are excluded"
    printfn "from the risk columns below."
    printfn ""
    printfn "%-24s %12s %12s %10s" "kind" "userCode" "generated" "total"
    printfn "%s" (String('-', 62))
    for KeyValue(kind, (user, generated)) in counts |> Seq.sortByDescending (fun kv -> fst kv.Value + snd kv.Value) do
        let flag =
            if riskyKinds.Contains kind && user > 0 then "  <-- RISK"
            elif riskyKinds.Contains kind then "  (generated only)"
            else ""
        printfn "%-24s %12d %12d %10d%s" kind user generated (user + generated) flag
    printfn "%s" (String('-', 62))
    printfn "%-24s %12d %12d %10d" "TOTAL" (total - totalGenerated) totalGenerated total

    printfn ""
    printfn "=== risky-kind sites (USER CODE ONLY) ==="
    if riskySites.Count = 0 then
        printfn "(none in user code)"
    else
        for KeyValue(kind, sites) in riskySites |> Seq.sortBy (fun kv -> kv.Key) do
            printfn ""
            printfn "%s (%d user-code nodes):" kind sites.Count
            let grouped =
                sites
                |> Seq.countBy id
                |> Seq.sortByDescending snd
                |> Seq.toList
            for (site, n) in grouped |> List.truncate 40 do
                printfn "    %s%s" site (if n > 1 then sprintf "  x%d" n else "")
            if grouped.Length > 40 then
                printfn "    ... and %d more distinct site(s)" (grouped.Length - 40)

// ---------------------------------------------------------------------------
// Typed tree dump (T1)
// ---------------------------------------------------------------------------

let dumpTypedTree (entry: string) (paths: string list) =
    let results = parseAndCheckFSharpMany paths
    let mutable found = false

    let rec dump depth (e: FSharpExpr) =
        let pad = String(' ', depth * 2)
        let r = e.Range
        let extra =
            match e with
            | CallWithWitnesses(_, mfv, _, _, _, _) -> sprintf " -> %s" mfv.FullName
            | Call(_, mfv, _, _, _) -> sprintf " -> %s" mfv.FullName
            | Value v -> sprintf " %s" v.DisplayName
            | TraitCall(_, name, _, _, _, _) -> sprintf " trait %s" name
            | _ -> ""
        printfn "%s%s [%d:%d] : %s%s" pad (nodeKind e) r.StartLine r.StartColumn (e.Type.Format(FSharpDisplayContext.Empty)) extra
        if depth < 40 then
            for c in childrenOf e do
                dump (depth + 1) c

    let rec find (d: FSharpImplementationFileDeclaration) =
        match d with
        | FSharpImplementationFileDeclaration.Entity(_, subs) -> for s in subs do find s
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(mfv, ps, body) ->
            if mfv.CompiledName = entry || mfv.DisplayName = entry then
                found <- true
                printfn ""
                printfn "=== typed tree: %s ===" mfv.FullName
                printfn "declared: %s:%d" mfv.DeclarationLocation.FileName mfv.DeclarationLocation.StartLine
                // The DECLARED parameter groups. These are what the call sites must agree with:
                // FCS flattens a tuple-typed top-level parameter into one arg per element, so a
                // `Score -> Score -> Score` can arrive here as EIGHT ints.
                printfn
                    "params: %s"
                    (ps
                     |> List.map (fun g ->
                         g
                         |> List.map (fun (p: FSharpMemberOrFunctionOrValue) ->
                             sprintf "%s:%s" p.CompiledName (p.FullType.Format FSharpDisplayContext.Empty))
                         |> String.concat ", ")
                     |> List.map (sprintf "(%s)")
                     |> String.concat " ")
                printfn ""
                dump 0 body
        | FSharpImplementationFileDeclaration.InitAction _ -> ()

    for file in results.AssemblyContents.ImplementationFiles do
        for decl in file.Declarations do
            find decl

    if not found then
        failwithf "typed-frontend: no top-level binding named '%s' in corpus" entry

// ---------------------------------------------------------------------------
// T2: identity differential
// ---------------------------------------------------------------------------

type CallIdentity =
    { File: string
      StartLine: int
      StartCol: int
      EndLine: int
      EndCol: int
      /// Compiled name of the resolved symbol.
      CompiledName: string
      /// Declaring entity's full name (the checker's ground truth for "who is this").
      Entity: string
      /// True when the symbol is declared inside the corpus we compiled (a source
      /// binding); false when it comes from FSharp.Core / BCL / another assembly.
      IsCorpusSource: bool
      Kind: string }

/// Every Call / CallWithWitnesses in the typed corpus, with its resolved symbol.
let typedCallIdentities (paths: string list) =
    let corpus =
        paths
        |> List.map (fun p -> Path.GetFullPath p)
        |> HashSet<string>
        :> ICollection<string>
    let results = parseAndCheckFSharpMany paths
    let calls = ResizeArray<CallIdentity>()

    let entityName (mfv: FSharpMemberOrFunctionOrValue) =
        try
            match mfv.DeclaringEntity with
            | Some e -> e.FullName
            | None -> "<no-entity>"
        with _ -> "<no-entity>"

    let addCall (e: FSharpExpr) (mfv: FSharpMemberOrFunctionOrValue) kind =
        let r = e.Range
        let declFile =
            try Path.GetFullPath mfv.DeclarationLocation.FileName
            with _ -> ""
        calls.Add
            { File = r.FileName
              StartLine = r.StartLine
              StartCol = r.StartColumn
              EndLine = r.EndLine
              EndCol = r.EndColumn
              CompiledName = mfv.CompiledName
              Entity = entityName mfv
              IsCorpusSource = corpus.Contains declFile
              Kind = kind }

    results
    |> walkResults (fun e ->
        match e with
        | CallWithWitnesses(_, mfv, _, _, witnesses, _) when not (List.isEmpty witnesses) ->
            addCall e mfv "CallWithWitnesses"
        | Call(_, mfv, _, _, _) -> addCall e mfv "Call"
        | _ -> ())

    List.ofSeq calls

/// Diff the legacy name-based classifier against the checker's resolved symbols.
///
/// Ground truth from the checker:
///   symbol declared in corpus  => the call targets a SOURCE binding
///   symbol from another assembly => the call targets a FRAMEWORK/library symbol
/// Legacy verdicts:
///   SourceBindingCallee => legacy believes it is a source binding
///   SemanticCallee      => legacy believes it is a framework symbol (and attaches semantic facts)
///   UnresolvedCallee    => legacy could not resolve it
let reportIdentityDiff (legacy: IdentityLog.Entry list) (typed: CallIdentity list) =
    // Correlation key: (file, line, NAME).
    //
    // We deliberately do NOT correlate on position alone. The legacy classifier
    // carries no range of its own - we recover one from the innermost expression
    // being lowered - and two different calls can share a start position, which
    // silently mis-pairs them (e.g. the `<>` in `f (a <> b)` pairing with `f`).
    // Requiring the resolved name to match makes a correlation trustworthy;
    // anything we cannot name-match is reported as uncorrelated rather than guessed.
    let byLineName = Dictionary<string * int * string, CallIdentity>()
    for c in typed do
        let file = Path.GetFullPath c.File
        byLineName[(file, c.StartLine, c.CompiledName)] <- c
        // operators: legacy uses op_* names, display name is the symbol itself
        byLineName[(file, c.StartLine, c.CompiledName.Replace("op_", ""))] <- c

    // The legacy front-end re-lowers the same code on each shape-inference pass, so
    // the raw log repeats each site. Collapse to distinct (site, name, verdict).
    let legacy =
        legacy
        |> List.distinctBy (fun e -> (e.File, e.StartLine, e.StartCol, e.LastName, e.Resolution))

    let mutable matched = 0
    let mutable unmatched = 0
    let divergences = ResizeArray<string * IdentityLog.Entry * CallIdentity>()
    let agreements = Dictionary<string, int>()

    let bump (k: string) =
        agreements[k] <- (match agreements.TryGetValue k with | true, n -> n + 1 | _ -> 1)

    for e in legacy do
        let file = try Path.GetFullPath e.File with _ -> e.File
        let hit =
            match byLineName.TryGetValue((file, e.StartLine, e.LastName)) with
            | true, c -> Some c
            | _ -> None
        match hit with
        | None -> unmatched <- unmatched + 1
        | Some c ->
            matched <- matched + 1
            let category =
                match e.Resolution, c.IsCorpusSource with
                | "SourceBindingCallee", true -> "agree:source"
                | "SemanticCallee", false -> "agree:framework"
                // Legacy deliberately intercepts some CORPUS functions (e.g. Unicode.Ucd.*)
                // and maps them to native semantic ops. That is by design - but it is keyed
                // on the callee's LAST NAME, so any function anywhere sharing that name is
                // intercepted too. Not a miscompile; a precision risk the typed tree fixes
                // by keying on DeclaringEntity + CompiledName instead.
                | "SemanticCallee", true -> "intercepted: corpus symbol mapped to native semantic op (by design, name-keyed)"
                // The dangerous one: legacy believes this is a source binding, so it drops
                // the entire semantic-fact set (Program.fs:7866-7874) with no diagnostic.
                | "SourceBindingCallee", false -> "DIVERGE: legacy=SourceBinding but symbol is EXTERNAL (semantic facts annihilated)"
                | "UnresolvedCallee", true -> "DIVERGE: legacy could NOT resolve a CORPUS source symbol"
                | "UnresolvedCallee", false -> "DIVERGE: legacy could NOT resolve an EXTERNAL symbol"
                | r, _ -> sprintf "unknown-resolution:%s" r
            bump category
            if category.StartsWith "DIVERGE" then
                divergences.Add(category, e, c)

    printfn ""
    printfn "=== identity differential (legacy name-based vs checker symbols) ==="
    printfn "legacy classifications (distinct site+verdict) : %d" (List.length legacy)
    printfn "typed calls in corpus                          : %d" (List.length typed)
    printfn "correlated by (file, line, name)               : %d" matched
    printfn "uncorrelated                                   : %d" unmatched
    printfn ""
    printfn "note: the legacy front-end lowers only what is reachable from the entry point,"
    printfn "and it also classifies callable references that are not Call nodes in the typed"
    printfn "tree (first-class function values, partial applications). Uncorrelated entries"
    printfn "are therefore expected and are NOT counted as divergences."
    printfn ""
    printfn "%-58s %8s" "category" "count"
    printfn "%s" (String('-', 68))
    for KeyValue(k, n) in agreements |> Seq.sortByDescending (fun kv -> kv.Value) do
        printfn "%-58s %8d" k n
    printfn "%s" (String('-', 68))
    printfn "DIVERGENCES: %d" divergences.Count

    if divergences.Count > 0 then
        printfn ""
        printfn "=== divergences (candidate latent miscompiles) ==="
        let grouped =
            divergences
            |> Seq.groupBy (fun (cat, _, _) -> cat)
            |> Seq.sortByDescending (fun (_, xs) -> Seq.length xs)
        for (cat, items) in grouped do
            let items = List.ofSeq items
            printfn ""
            printfn "%s  (%d)" cat items.Length
            // Collapse to distinct (name, entity) pairs: the same mis-resolution
            // usually repeats at many call sites.
            let distinct =
                items
                |> List.map (fun (_, e, c) -> (e.LastName, c.Entity, c.CompiledName, e.SemanticFacts))
                |> List.countBy id
                |> List.sortByDescending snd
            for ((lastName, entity, compiled, facts), n) in distinct |> List.truncate 40 do
                printfn "    %-28s -> %s.%s   (legacy facts=%d, %d site(s))" lastName entity compiled facts n
            if distinct.Length > 40 then
                printfn "    ... and %d more distinct symbol(s)" (distinct.Length - 40)
            printfn "  example sites:"
            for (_, e, c) in items |> List.truncate 8 do
                printfn "    %s:%d:%d  legacy=%s(%s facts=%d)  checker=%s.%s"
                    (Path.GetFileName e.File) e.StartLine e.StartCol e.Resolution e.LastName e.SemanticFacts c.Entity c.CompiledName
