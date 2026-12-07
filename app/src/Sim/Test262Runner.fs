/// test262 (the ECMAScript conformance suite) runner.
///
///   App --test262 [--tier baseline|hl] [--filter <path-substring>] [--jobs N] [--out <dir>]
///                 [--timeout <s>] [--mem-gib <GiB>] [--root <test262 checkout>] [--compare <pass list>]
///                 [--write-pass-list <file>] [--only <file of paths>] [--recycle N] [--any-commit]
///   App --test262-report --baseline <results.tsv> --hl <results.tsv> --out <status.md> [--disagree <file>]
///   App --test262-worker --tier baseline|hl --root <dir>      (internal: one engine process)
///
/// The supervisor (`--test262`) runs no JavaScript. It starts N worker processes, hands each one case
/// (a test file and a mode) at a time over stdin and reads one result line back. A worker keeps its
/// engine across cases but resets the world before each one (Js.Program.resetEngineForTesting, the
/// same reset the suspension conformance gate uses), so cases cannot leak into each other. A case that
/// runs past its time limit, a worker past its memory guard, or a worker that dies ends that worker: the
/// case is recorded as timeout / crash and a fresh worker takes the next case.
///
/// The test262 checkout lives outside the repository (default ~/Dev/test262) at the commit pinned in
/// tests/test262/config; the runner refuses another commit unless --any-commit is given.
module App.Sim.Test262Runner

open System
open System.IO
open System.Text
open System.Collections.Generic
open System.Collections.Concurrent
open System.Diagnostics

// ---------------------------------------------------------------------------
// Configuration
// ---------------------------------------------------------------------------

let private repoFile (rel: string) =
    // The App binary runs from app/bin/<cfg>/<tfm>; walk up to the repository root.
    let rec up (dir: DirectoryInfo) =
        if isNull dir then None
        elif File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")) && Directory.Exists(Path.Combine(dir.FullName, "tests")) then
            Some (Path.Combine(dir.FullName, rel))
        else up dir.Parent
    match up (DirectoryInfo(AppContext.BaseDirectory)) with
    | Some p -> p
    | None -> Path.Combine(Directory.GetCurrentDirectory(), rel)

/// tests/test262/config: `key=value` lines (commit, url).
let private readConfig () =
    let path = repoFile "tests/test262/config"
    if File.Exists path then
        File.ReadAllLines path
        |> Array.choose (fun l ->
            let l = l.Trim()
            if l = "" || l.StartsWith "#" then None
            else
                match l.IndexOf '=' with
                | -1 -> None
                | i -> Some (l.Substring(0, i).Trim(), l.Substring(i + 1).Trim()))
        |> Map.ofArray
    else Map.empty

let private defaultRoot () =
    Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, "Dev", "test262")

let private gitHead (root: string) =
    try
        let psi = ProcessStartInfo("git", sprintf "-C \"%s\" rev-parse HEAD" root)
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        use p = Process.Start psi
        let s = p.StandardOutput.ReadToEnd().Trim()
        p.WaitForExit()
        if p.ExitCode = 0 then Some s else None
    with _ -> None

// ---------------------------------------------------------------------------
// Metadata (the YAML front matter between /*--- and ---*/)
// ---------------------------------------------------------------------------

type Meta =
    { Includes: string list
      Flags: Set<string>
      Features: string list
      NegativePhase: string option
      NegativeType: string option }

let private stripItem (s: string) =
    let s = s.Trim()
    let s = if s.Length >= 2 && (s.[0] = '"' || s.[0] = '\'') && s.[s.Length - 1] = s.[0] then s.Substring(1, s.Length - 2) else s
    s.Trim()

let private inlineList (v: string) =
    let v = v.Trim()
    if v.StartsWith "[" then
        let inner = v.TrimStart('[').TrimEnd(']')
        inner.Split(',', StringSplitOptions.RemoveEmptyEntries) |> Array.map stripItem |> Array.filter ((<>) "") |> List.ofArray
    elif v = "" then []
    else [ stripItem v ]

let parseMeta (source: string) : Meta =
    let empty = { Includes = []; Flags = Set.empty; Features = []; NegativePhase = None; NegativeType = None }
    let start = source.IndexOf "/*---"
    if start < 0 then empty
    else
    let stop = source.IndexOf("---*/", start)
    if stop < 0 then empty
    else
    let yaml = source.Substring(start + 5, stop - start - 5)
    let lines = yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
    let mutable includes = []
    let mutable flags = []
    let mutable features = []
    let mutable phase = None
    let mutable typ = None
    let mutable current = ""   // the top-level key whose block we are in
    for raw in lines do
        if raw.Trim() = "" then ()
        else
        let indented = raw.[0] = ' ' || raw.[0] = '\t'
        if not indented then
            match raw.IndexOf ':' with
            | -1 -> current <- ""
            | i ->
                let key = raw.Substring(0, i).Trim()
                let value = raw.Substring(i + 1)
                current <- key
                match key with
                | "includes" -> includes <- includes @ inlineList value
                | "flags" -> flags <- flags @ inlineList value
                | "features" -> features <- features @ inlineList value
                | _ -> ()
        else
            let t = raw.Trim()
            if t.StartsWith "- " || t = "-" then
                let item = stripItem (t.Substring 1)
                match current with
                | "includes" -> includes <- includes @ [ item ]
                | "flags" -> flags <- flags @ [ item ]
                | "features" -> features <- features @ [ item ]
                | _ -> ()
            elif current = "negative" then
                match t.IndexOf ':' with
                | -1 -> ()
                | i ->
                    let k = t.Substring(0, i).Trim()
                    let v = stripItem (t.Substring(i + 1))
                    if k = "phase" then phase <- Some v
                    elif k = "type" then typ <- Some v
    { Includes = includes; Flags = Set.ofList flags; Features = features; NegativePhase = phase; NegativeType = typ }

// ---------------------------------------------------------------------------
// Cases and scenarios
// ---------------------------------------------------------------------------

/// How a file runs: `strict` (prefixed "use strict";), `sloppy`, `raw` (as-is, no harness), `module`.
type Scenario = { Path: string; Mode: string }

/// Host capabilities the runner does not provide. A case that needs one is skipped with the reason.
let private hostSkipReason (meta: Meta) (source: string) : string option =
    let has (f: string) = List.contains f meta.Features
    if meta.Flags.Contains "CanBlockIsTrue" then Some "host: the main thread cannot block (browser host is CanBlockIsFalse)"
    elif has "cross-realm" || source.Contains "$262.createRealm" then Some "host: no $262.createRealm"
    elif has "IsHTMLDDA" || source.Contains "$262.IsHTMLDDA" then Some "host: no $262.IsHTMLDDA"
    elif source.Contains "$262.agent" then Some "host: no $262.agent (no worker agents)"
    elif source.Contains "$262.AbstractModuleSource" then Some "host: no $262.AbstractModuleSource"
    else None

let scenariosOf (meta: Meta) : string list =
    if meta.Flags.Contains "module" then [ "module" ]
    elif meta.Flags.Contains "raw" then [ "raw" ]
    elif meta.Flags.Contains "onlyStrict" then [ "strict" ]
    elif meta.Flags.Contains "noStrict" then [ "sloppy" ]
    else [ "sloppy"; "strict" ]

let enumerateFiles (root: string) (filter: string) : string list =
    let testDir = Path.Combine(root, "test")
    Directory.EnumerateFiles(testDir, "*.js", SearchOption.AllDirectories)
    |> Seq.map (fun f -> Path.GetRelativePath(testDir, f).Replace('\\', '/'))
    |> Seq.filter (fun rel -> not (rel.Contains "_FIXTURE"))
    |> Seq.filter (fun rel -> String.IsNullOrEmpty filter || rel.Contains filter)
    |> Seq.sort
    |> List.ofSeq

// ---------------------------------------------------------------------------
// Worker: runs cases in one engine process
// ---------------------------------------------------------------------------

let private marker = "@@T262 "

let private flatten (s: string) =
    // One line of the results file: no control characters (a NUL makes text tools treat the file as binary).
    let t = String((if isNull s then "" else s).ToCharArray() |> Array.map (fun c -> if Char.IsControl c || c = '\u2028' || c = '\u2029' then ' ' else c))
    if t.Length > 400 then t.Substring(0, 400) + "..." else t

/// Host definitions put before the harness. `print` collects into a string (not an array: tests
/// replace Array.prototype methods); `$262` holds what is cheap to provide.
let private hostPrelude =
    String.concat "\n" [
        "var __t262out = '';"
        "function print(m) { __t262out = __t262out + m + '\\n'; }"
        "var $262 = (function () {"
        "  var forceGc = typeof __forceMinorGC === 'function' ? __forceMinorGC : undefined;"
        "  var transfer = typeof ArrayBuffer === 'function' && ArrayBuffer.prototype ? ArrayBuffer.prototype.transfer : undefined;"
        "  var indirectEval = eval;"
        "  var host = {"
        "    global: globalThis,"
        "    gc: function () { if (forceGc) forceGc(); },"
        "    evalScript: function (src) { return indirectEval(src); },"
        "    detachArrayBuffer: function (buffer) {"
        "      if (typeof transfer !== 'function') throw new TypeError('$262.detachArrayBuffer: ArrayBuffer.prototype.transfer is missing');"
        "      transfer.call(buffer); return null;"
        "    }"
        "  };"
        "  return host;"
        "})();"
        "" ]

type private Harness(root: string) =
    let cache = Dictionary<string, string>()
    member _.Get(name: string) =
        match cache.TryGetValue name with
        | true, s -> s
        | _ ->
            let s = File.ReadAllText(Path.Combine(root, "harness", name))
            cache.[name] <- s
            s

/// stderr tee: on the HL tier the compile log proves which tier compiled the case.
type private CompileLogTee(inner: TextWriter) =
    inherit TextWriter()
    let captured = StringBuilder()
    override _.Encoding = inner.Encoding
    override _.Write(c: char) = lock captured (fun () -> captured.Append c |> ignore); inner.Write c
    override _.Write(s: string) = lock captured (fun () -> captured.Append s |> ignore); inner.Write s
    override _.Flush() = inner.Flush()
    member _.Take() = lock captured (fun () -> let t = captured.ToString() in captured.Clear() |> ignore; t)

type private Observed =
    | Completed of output: string
    | CompileError of string     // the compiler rejected the script (parse / early error / unsupported)
    | RuntimeError of string     // an uncaught JS exception

let private uncaughtPrefix = "Uncaught JavaScript exception in "

let private classify (ex: exn) : Observed =
    let rec inner (e: exn) =
        match e with
        | :? System.Reflection.TargetInvocationException as t when not (isNull t.InnerException) -> inner t.InnerException
        | :? AggregateException as a when a.InnerExceptions.Count = 1 -> inner a.InnerExceptions.[0]
        | _ -> e
    let e = inner ex
    let msg = if isNull e.Message then "" else e.Message
    if msg.Contains uncaughtPrefix then RuntimeError msg else CompileError (sprintf "%s: %s" (e.GetType().Name) msg)

/// The error name of an uncaught exception as the engine describes it:
/// "Uncaught JavaScript exception in <label>: 0x<bits> detail=value=<String(value)> name=<name> message=... stack=...".
let private thrownName (msg: string) : string =
    let m = System.Text.RegularExpressions.Regex.Match(msg, @" name=([A-Za-z_$][\w$]*)")
    if m.Success && m.Groups.[1].Value <> "undefined" then m.Groups.[1].Value
    else
        let v = System.Text.RegularExpressions.Regex.Match(msg, @"value=([A-Za-z_$][\w$]*)")
        if v.Success then v.Groups.[1].Value else "?"

/// The thrown value's text, without the engine's framing.
let private thrownText (msg: string) : string =
    let i = msg.IndexOf "value="
    if i < 0 then msg
    else
        let rest = msg.Substring(i + 6)
        let j = rest.IndexOf " name="
        if j >= 0 then rest.Substring(0, j) else rest

/// A compile-time failure counts as the parser / early-error rejection a negative parse test wants,
/// unless it is the compiler giving up on something it does not support or an internal fault.
let private isSyntaxRejection (msg: string) =
    not (System.Text.RegularExpressions.Regex.IsMatch(
            msg,
            @"unsupported|not supported|not implemented|NotImplemented|NullReference|IndexOutOfRange|KeyNotFound|InvalidCast|StackOverflow|Invalid primop|Error compiling function|TIER VIOLATION",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase))

type private Worker(root: string, tier: string) =
    let harness = Harness(root)
    let originalStderr = Console.Error
    let tee = new CompileLogTee(originalStderr)

    member _.Init() =
        match tier with
        | "baseline" ->
            for k in [| "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |] do
                Environment.SetEnvironmentVariable(k, "1")
            Environment.SetEnvironmentVariable("JS_DIRECT_OPTIMIZING", null)
            Js.Compile.Compile.useBaselineJIT <- true
        | "hl" ->
            Environment.SetEnvironmentVariable("JS_BASELINE_V4", null)
            Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", null)
            Environment.SetEnvironmentVariable("JS_DIRECT_OPTIMIZING", "1")
            Js.Compile.Compile.useBaselineJIT <- false
            Console.SetError tee
        | other -> failwithf "--tier %s: expected baseline or hl" other
        Js.Program.resetEngineForTesting()
        Js.Program.ensureJitInitialized() |> ignore

    member private _.Source(meta: Meta, source: string, strict: bool) =
        let sb = StringBuilder()
        if strict then sb.Append("\"use strict\";\n") |> ignore
        sb.Append(hostPrelude) |> ignore
        for inc in [ "assert.js"; "sta.js" ] @ (if meta.Flags.Contains "async" then [ "doneprintHandle.js" ] else []) @ meta.Includes do
            sb.Append(harness.Get inc).Append('\n') |> ignore
        sb.Append(source).Append("\n;void 0;\n") |> ignore
        sb.ToString()

    member private _.HarnessOnly(meta: Meta) =
        let sb = StringBuilder()
        sb.Append(hostPrelude) |> ignore
        for inc in [ "assert.js"; "sta.js" ] @ (if meta.Flags.Contains "async" then [ "doneprintHandle.js" ] else []) @ meta.Includes do
            sb.Append(harness.Get inc).Append('\n') |> ignore
        sb.Append(";void 0;\n") |> ignore
        sb.ToString()

    member private _.ReadOutput() =
        try Js.Program.runToString "typeof __t262out === 'string' ? __t262out : ''"
        with _ -> ""

    member this.Observe(rel: string, mode: string) : Observed * Meta =
        let full = Path.Combine(root, "test", rel)
        let source = File.ReadAllText full
        let meta = parseMeta source
        Js.Program.resetEngineForTesting()
        let obs =
            try
                match mode with
                | "raw" ->
                    Js.Program.runToString source |> ignore
                    Completed ""
                | "module" ->
                    // The harness runs as a classic script in the same world, then the module graph from files.
                    Js.Program.runToString (this.HarnessOnly meta) |> ignore
                    Js.Program.runModuleToString full |> ignore
                    Completed (this.ReadOutput())
                | _ ->
                    Js.Program.runToString (this.Source(meta, source, (mode = "strict"))) |> ignore
                    Completed (this.ReadOutput())
            with ex -> classify ex
        obs, meta

    member this.Run(rel: string, mode: string) : string * string =
        if tier = "hl" then tee.Take() |> ignore
        let obs, meta = this.Observe(rel, mode)
        let log = if tier = "hl" then tee.Take() else ""
        let verdict =
            match meta.NegativePhase, obs with
            | Some phase, Completed _ ->
                "fail", sprintf "expected %s %s, but the script completed" phase (defaultArg meta.NegativeType "error")
            | Some ("parse" | "resolution" as phase), CompileError m ->
                if isSyntaxRejection m then "pass", "rejected at compile: " + flatten m
                else "fail", sprintf "expected %s %s, compiler failed otherwise: %s" phase (defaultArg meta.NegativeType "") (flatten m)
            | Some ("parse" | "resolution" as phase), RuntimeError m ->
                "fail", sprintf "expected %s-phase %s, thrown at runtime: %s" phase (defaultArg meta.NegativeType "") (flatten (thrownText m))
            | Some _, RuntimeError m ->
                let want = defaultArg meta.NegativeType ""
                let got = thrownName m
                if got = want then "pass", "" else "fail", sprintf "expected runtime %s, got %s (%s)" want got (flatten (thrownText m))
            | Some _, CompileError m ->
                "fail", sprintf "expected runtime %s, compile failed: %s" (defaultArg meta.NegativeType "") (flatten m)
            | None, CompileError m -> "fail", "compile: " + flatten m
            | None, RuntimeError m -> "fail", "uncaught: " + flatten (thrownText m)
            | None, Completed out ->
                if meta.Flags.Contains "async" then
                    if out.Contains "Test262:AsyncTestComplete" then "pass", ""
                    else
                        let i = out.IndexOf "Test262:AsyncTestFailure:"
                        if i >= 0 then "fail", "async: " + flatten (out.Substring(i + 25))
                        else "fail", "async: $DONE was never called"
                else "pass", ""
        // HL: a passing case must have been compiled by the HL/CPS branch.
        match verdict with
        | "pass", _ when tier = "hl" && mode <> "module" && not (log.Contains "[jsir-wrapper] branch=hl-cps") ->
            "fail", "TIER VIOLATION: no HL/CPS compile in the compile log"
        | v -> v

let runWorker (argv: string list) : int =
    let rec opt name = function
        | k :: v :: _ when k = name -> Some v
        | _ :: rest -> opt name rest
        | [] -> None
    let tier = defaultArg (opt "--tier" argv) "baseline"
    let root = defaultArg (opt "--root" argv) (defaultRoot ())
    let out = Console.Out
    let w = Worker(root, tier)
    w.Init()
    out.WriteLine(marker + "READY")
    out.Flush()
    let mutable line = Console.In.ReadLine()
    while not (isNull line) do
        match line.Split('\t') with
        | [| rel; mode |] ->
            let status, reason =
                try w.Run(rel, mode)
                with ex -> "fail", "runner: " + flatten ex.Message
            out.WriteLine(sprintf "\n%s%s\t%s" marker status reason)
            out.Flush()
        | _ -> ()
        line <- Console.In.ReadLine()
    0

// ---------------------------------------------------------------------------
// Supervisor
// ---------------------------------------------------------------------------

type Result = { Path: string; Mode: string; Status: string; Reason: string }

type private WorkerProc(tier: string, root: string, memLimitBytes: int64, budgetMs: int) =
    let mutable proc: Process = null
    let lines = new BlockingCollection<string>()
    let stderrTail = Queue<string>()
    let mutable fatal: string = null
    let mutable cases = 0

    member _.Cases = cases

    member this.Start() =
        let exe = Environment.ProcessPath
        let psi =
            if Path.GetFileNameWithoutExtension(exe) = "dotnet" then
                ProcessStartInfo(exe, sprintf "\"%s\" --test262-worker --tier %s --root \"%s\"" (Reflection.Assembly.GetEntryAssembly().Location) tier root)
            else ProcessStartInfo(exe, sprintf "--test262-worker --tier %s --root \"%s\"" tier root)
        psi.UseShellExecute <- false
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
        // The engine's own execution budget (baseline code only) ends the worker with exit code 124.
        psi.Environment.["JS_BASELINE_EXEC_TIMEOUT_MS"] <- string budgetMs
        let p = new Process(StartInfo = psi)
        let col = lines
        p.OutputDataReceived.Add(fun e ->
            if isNull e.Data then (try col.Add null with _ -> ())
            else
                let i = e.Data.IndexOf marker
                if i >= 0 then (try col.Add(e.Data.Substring(i + marker.Length)) with _ -> ())
                else this.Note e.Data)
        p.ErrorDataReceived.Add(fun e -> if not (isNull e.Data) then this.Note e.Data)
        p.Start() |> ignore
        p.BeginOutputReadLine()
        p.BeginErrorReadLine()
        proc <- p
        cases <- 0
        // Startup (runtime snapshot load) has its own limit.
        match this.Wait(180.0) with
        | Choice1Of2 "READY" -> ()
        | Choice1Of2 other -> failwithf "test262 worker: unexpected first line %s" other
        | Choice2Of2 why -> failwithf "test262 worker did not start: %s %s" why (this.Tail())

    /// The last lines the worker wrote (stdout and stderr), and the first fatal message of the current case.
    member _.Note(line: string) =
        lock stderrTail (fun () ->
            if isNull fatal && (line.Contains "FATAL" || line.Contains "Unhandled exception" || line.Contains "Stack overflow") then fatal <- line
            stderrTail.Enqueue line
            while stderrTail.Count > 6 do stderrTail.Dequeue() |> ignore)

    member _.Tail() =
        lock stderrTail (fun () ->
            let tail = String.Join(" | ", stderrTail |> Seq.map flatten |> Seq.filter (fun s -> s <> ""))
            if isNull fatal then tail else flatten fatal + " || " + tail)

    /// A protocol line, or why none came (timeout / memory / exit).
    member _.Wait(seconds: float) : Choice<string, string> =
        let sw = Stopwatch.StartNew()
        let mutable result = None
        while result.IsNone do
            let mutable item = null
            if lines.TryTake(&item, 200) then
                result <-
                    Some (
                        if isNull item then
                            let code = try (if proc.WaitForExit 5000 then string proc.ExitCode else "?") with _ -> "?"
                            if code = "124" then Choice2Of2 "timeout: the engine's execution budget ended the worker (exit 124)"
                            else Choice2Of2 (sprintf "worker exited (code %s)" code)
                        else Choice1Of2 item)
            elif sw.Elapsed.TotalSeconds > seconds then
                result <- Some (Choice2Of2 (sprintf "timeout after %.0fs" seconds))
            else
                try
                    proc.Refresh()
                    if not proc.HasExited && proc.WorkingSet64 > memLimitBytes then
                        result <- Some (Choice2Of2 (sprintf "memory guard: worker RSS %d MiB > %d MiB" (proc.WorkingSet64 >>> 20) (memLimitBytes >>> 20)))
                with _ -> ()
        result.Value

    member this.RunCase(rel: string, mode: string, timeout: float) : string * string =
        cases <- cases + 1
        lock stderrTail (fun () -> fatal <- null)
        let ok =
            try proc.StandardInput.WriteLine(rel + "\t" + mode); proc.StandardInput.Flush(); true
            with _ -> false
        if not ok then "crash", "worker pipe closed " + this.Tail()
        else
        match this.Wait timeout with
        | Choice1Of2 line ->
            match line.Split('\t', 2) with
            | [| status; reason |] -> status, reason
            | _ -> "fail", "bad worker line: " + line
        | Choice2Of2 why ->
            let status = if why.StartsWith "timeout" then "timeout" else "crash"
            let tail = this.Tail()
            this.Kill()
            status, (if status = "crash" then why + " " + tail else why)

    member _.Kill() =
        if not (isNull proc) then
            (try if not proc.HasExited then proc.Kill(true) with _ -> ())
            (try proc.WaitForExit(5000) |> ignore with _ -> ())
            proc.Dispose()
            proc <- null
            // drain any queued lines of the dead process
            let mutable x = null
            while lines.TryTake(&x) do ()

    member _.Alive = not (isNull proc) && not proc.HasExited

let private fileStatus (rows: Result list) =
    if rows |> List.exists (fun r -> r.Status <> "pass" && r.Status <> "skip") then "fail"
    elif rows |> List.forall (fun r -> r.Status = "skip") then "skip"
    else "pass"

let writeResults (path: string) (header: string list) (results: Result seq) =
    use w = new StreamWriter(path, false, Text.UTF8Encoding(false))
    for h in header do w.WriteLine("# " + h)
    for r in results |> Seq.sortBy (fun r -> r.Path, r.Mode) do
        w.WriteLine(sprintf "%s\t%s\t%s\t%s" r.Path r.Mode r.Status r.Reason)

let readResults (path: string) : Result list =
    File.ReadAllLines path
    |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#"))
    |> Array.map (fun l ->
        let p = l.Split('\t')
        { Path = p.[0]; Mode = p.[1]; Status = p.[2]; Reason = (if p.Length > 3 then p.[3] else "") })
    |> List.ofArray

let private readPassList (path: string) =
    File.ReadAllLines path
    |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#"))
    |> Array.map (fun l -> let p = l.Split('\t') in p.[0], p.[1])
    |> Set.ofArray

let private writePassList (path: string) (tier: string) (commit: string) (results: Result seq) =
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath path)) |> ignore
    use w = new StreamWriter(path, false, Text.UTF8Encoding(false))
    w.WriteLine(sprintf "# test262 cases that pass on the %s tier (path<TAB>mode), test262 %s" tier commit)
    for r in results |> Seq.filter (fun r -> r.Status = "pass") |> Seq.sortBy (fun r -> r.Path, r.Mode) do
        w.WriteLine(r.Path + "\t" + r.Mode)

let runSupervisor (argv: string list) : int =
    let rec opt name = function
        | k :: v :: _ when k = name -> Some v
        | _ :: rest -> opt name rest
        | [] -> None
    let has name = List.contains name argv
    let tier = defaultArg (opt "--tier" argv) "baseline"
    if tier <> "baseline" && tier <> "hl" then failwithf "--tier %s: expected baseline or hl" tier
    let config = readConfig ()
    let root = opt "--root" argv |> Option.orElse (Map.tryFind "root" config |> Option.map (fun r -> r.Replace("~", Environment.GetFolderPath Environment.SpecialFolder.UserProfile))) |> Option.defaultValue (defaultRoot ())
    let filter = defaultArg (opt "--filter" argv) ""
    let jobs = opt "--jobs" argv |> Option.map int |> Option.defaultValue 2
    let timeout = opt "--timeout" argv |> Option.map float |> Option.defaultValue (if tier = "hl" then 30.0 else 12.0)
    let memGiB = opt "--mem-gib" argv |> Option.map float |> Option.defaultValue 4.0
    let recycle = opt "--recycle" argv |> Option.map int |> Option.defaultValue 2000
    let stamp = DateTime.Now.ToString "yyyyMMdd-HHmmss"
    let outDir =
        opt "--out" argv
        |> Option.defaultValue (Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, "Dev", "logs", "test262", sprintf "%s-%s" tier stamp))
    Directory.CreateDirectory outDir |> ignore
    let commit = defaultArg (gitHead root) "unknown"
    match Map.tryFind "commit" config with
    | Some pinned when pinned <> commit && not (has "--any-commit") ->
        eprintfn "test262 checkout %s is at %s, tests/test262/config pins %s (git -C %s checkout %s, or --any-commit)" root commit pinned root pinned
        exit 2
    | _ -> ()

    // --only <file>: only these test paths (a path, or path<TAB>mode, per line; `#` comments), e.g. a pass list.
    let only =
        opt "--only" argv
        |> Option.map (fun p ->
            File.ReadAllLines p
            |> Array.filter (fun l -> l.Trim() <> "" && not (l.StartsWith "#"))
            |> Array.map (fun l -> let parts = l.Split('\t') in parts.[0].Trim(), (if parts.Length > 1 then Some (parts.[1].Trim()) else None))
            |> Array.groupBy fst
            |> Array.map (fun (path, xs) -> path, (if xs |> Array.exists (snd >> Option.isNone) then None else Some (xs |> Array.choose snd |> Set.ofArray)))
            |> Map.ofArray)
    let files =
        let all = enumerateFiles root filter
        match only with
        | Some m -> all |> List.filter (fun f -> m.ContainsKey f)
        | None -> all
    let modeSelected rel mode =
        match only with
        | Some m -> (match Map.tryFind rel m with Some (Some modes) -> modes.Contains mode | Some None -> true | None -> false)
        | None -> true
    printfn "test262 %s: %d files under %s/test (filter '%s'), tier %s, %d workers, %.0fs per case, %.1f GiB per worker"
        commit files.Length root filter tier jobs timeout memGiB
    // Scenarios; host skips are decided here without an engine.
    let results = ConcurrentBag<Result>()
    let work = ConcurrentQueue<Scenario>()
    for rel in files do
        let source = File.ReadAllText(Path.Combine(root, "test", rel))
        let meta = parseMeta source
        let modes = scenariosOf meta |> List.filter (modeSelected rel)
        match hostSkipReason meta source with
        | Some why -> for m in modes do results.Add { Path = rel; Mode = m; Status = "skip"; Reason = why }
        | None -> for m in modes do work.Enqueue { Path = rel; Mode = m }
    let total = work.Count
    // Every result is also appended as it comes, so a run that is killed keeps what it did.
    let partial = new StreamWriter(Path.Combine(outDir, sprintf "results-%s.partial.tsv" tier), false, Text.UTF8Encoding(false))
    printfn "%d scenarios to run, %d skipped by the host" total results.Count
    Console.Out.Flush()
    let sw = Stopwatch.StartNew()
    let mutable done' = 0
    let memLimit = int64 (memGiB * 1024.0 * 1024.0 * 1024.0)
    let progress = obj ()
    let threads =
        [ for _ in 1 .. jobs ->
            let t =
                Threading.Thread((fun () ->
                    let w = WorkerProc(tier, root, memLimit, int (timeout * 1000.0) - 2000)
                    let mutable sc = Unchecked.defaultof<Scenario>
                    while work.TryDequeue(&sc) do
                        if not w.Alive || w.Cases >= recycle then
                            w.Kill()
                            w.Start()
                        let status, reason = w.RunCase(sc.Path, sc.Mode, timeout)
                        results.Add { Path = sc.Path; Mode = sc.Mode; Status = status; Reason = reason }
                        lock partial (fun () -> partial.WriteLine(sprintf "%s\t%s\t%s\t%s" sc.Path sc.Mode status reason); partial.Flush())
                        let n = Threading.Interlocked.Increment(&done')
                        if status = "timeout" || status = "crash" then
                            lock progress (fun () -> printfn "  %s %s [%s]: %s" status sc.Path sc.Mode reason)
                        if n % 500 = 0 then
                            lock progress (fun () ->
                                printfn "  %d/%d scenarios, %.0fs" n total sw.Elapsed.TotalSeconds
                                Console.Out.Flush())
                    w.Kill()), 16 * 1024 * 1024)
            t.Start()
            t ]
    for t in threads do t.Join()
    partial.Dispose()
    let all = results |> List.ofSeq
    let count s = all |> List.filter (fun r -> r.Status = s) |> List.length
    let resultsPath = Path.Combine(outDir, sprintf "results-%s.tsv" tier)
    writeResults resultsPath
        [ sprintf "test262 %s tier %s filter '%s' wall %.0fs" commit tier filter sw.Elapsed.TotalSeconds
          "path<TAB>mode<TAB>status<TAB>reason" ]
        all
    let byFile = all |> List.groupBy (fun r -> r.Path) |> List.map (fun (_, rows) -> fileStatus rows)
    let fcount s = byFile |> List.filter ((=) s) |> List.length
    printfn ""
    printfn "test262 %s tier %s: scenarios %d pass=%d fail=%d timeout=%d crash=%d skip=%d; files %d pass=%d fail=%d skip=%d; wall %.0fs"
        commit tier all.Length (count "pass") (count "fail") (count "timeout") (count "crash") (count "skip")
        byFile.Length (fcount "pass") (fcount "fail") (fcount "skip") sw.Elapsed.TotalSeconds
    printfn "results: %s" resultsPath
    match opt "--write-pass-list" argv with
    | Some p -> writePassList p tier commit all; printfn "pass list: %s" p
    | None -> ()
    match opt "--compare" argv with
    | None -> 0
    | Some passListPath ->
        let passed = readPassList passListPath
        let now = all |> List.map (fun r -> (r.Path, r.Mode), r) |> Map.ofList
        let regressions =
            passed |> Seq.choose (fun key ->
                match Map.tryFind key now with
                | Some r when r.Status <> "pass" -> Some r
                | _ -> None) |> List.ofSeq
        let newPasses = all |> List.filter (fun r -> r.Status = "pass" && not (passed.Contains (r.Path, r.Mode))) |> List.length
        printfn "compare with %s: %d regressions, %d new passes" passListPath regressions.Length newPasses
        for r in regressions do printfn "  REGRESSION %s [%s] %s: %s" r.Path r.Mode r.Status r.Reason
        if regressions.IsEmpty then 0 else 1

// ---------------------------------------------------------------------------
// Report: baseline and HL side by side
// ---------------------------------------------------------------------------

let private dirKey (depth: int) (rel: string) =
    let parts = rel.Split('/')
    // built-ins/X/prototype/<method> is one unit: a three-level key would lump every method of X together.
    let depth = if depth >= 3 && parts.Length > 3 && parts.[2] = "prototype" then depth + 1 else depth
    String.Join("/", parts |> Array.truncate (min depth (parts.Length - 1)))

let runReport (argv: string list) : int =
    let rec opt name = function
        | k :: v :: _ when k = name -> Some v
        | _ :: rest -> opt name rest
        | [] -> None
    let basePath = (opt "--baseline" argv).Value
    let hlPath = (opt "--hl" argv).Value
    let outPath = (opt "--out" argv).Value
    let root = defaultArg (opt "--root" argv) (defaultRoot ())
    let header (p: string) = File.ReadLines p |> Seq.tryHead |> Option.defaultValue ""
    let b = readResults basePath
    let h = readResults hlPath
    let perFile (rows: Result list) =
        rows |> List.groupBy (fun r -> r.Path) |> List.map (fun (p, rs) -> p, fileStatus rs) |> Map.ofList
    let bf = perFile b
    let hf = perFile h
    let files = Set.union (bf |> Map.keys |> Set.ofSeq) (hf |> Map.keys |> Set.ofSeq) |> List.ofSeq
    let features =
        files |> List.map (fun f ->
            let p = Path.Combine(root, "test", f)
            f, (if File.Exists p then (parseMeta (File.ReadAllText p)).Features else []))
        |> Map.ofList
    let sb = StringBuilder()
    let line (s: string) = sb.Append(s).Append('\n') |> ignore
    let st (m: Map<string, string>) f = defaultArg (Map.tryFind f m) "-"
    let rate (m: Map<string, string>) (fs: string list) =
        let ran = fs |> List.filter (fun f -> let s = st m f in s = "pass" || s = "fail")
        let p = ran |> List.filter (fun f -> st m f = "pass") |> List.length
        p, ran.Length
    let pct (p, n) = if n = 0 then "-" else sprintf "%d/%d (%.1f%%)" p n (100.0 * float p / float n)
    let skips m fs = fs |> List.filter (fun f -> st m f = "skip") |> List.length
    let scen (rows: Result list) s = rows |> List.filter (fun r -> r.Status = s) |> List.length
    line "# test262 status"
    line ""
    line "Generated by `App --test262-report` from the results of `App --test262 --tier baseline` and `--tier hl`."
    line "A file passes when every mode it runs in (strict, sloppy, raw or module) passes; timeouts and crashes count as failures."
    line "Pass rates are of the files that ran (skipped files excluded)."
    line ""
    line (sprintf "- baseline: `%s`" ((header basePath).TrimStart('#', ' ')))
    line (sprintf "- hl: `%s`" ((header hlPath).TrimStart('#', ' ')))
    line ""
    line "## Totals"
    line ""
    line "| tier | files run | files pass | rate | files skipped | scenarios | pass | fail | timeout | crash | skip |"
    line "|---|---|---|---|---|---|---|---|---|---|---|"
    for (name, m, rows) in [ "baseline", bf, b; "hl", hf, h ] do
        let p, n = rate m files
        line (sprintf "| %s | %d | %d | %s | %d | %d | %d | %d | %d | %d | %d |" name n p (pct (p, n)) (skips m files)
                rows.Length (scen rows "pass") (scen rows "fail") (scen rows "timeout") (scen rows "crash") (scen rows "skip"))
    line ""
    // disagreements by scenario
    let bmap = b |> List.map (fun r -> (r.Path, r.Mode), r) |> Map.ofList
    let disagree =
        h |> List.choose (fun r ->
            match Map.tryFind (r.Path, r.Mode) bmap with
            | Some br when (br.Status = "pass") <> (r.Status = "pass") && br.Status <> "skip" && r.Status <> "skip" -> Some (br, r)
            | _ -> None)
    let bOnly = disagree |> List.filter (fun (br, _) -> br.Status = "pass") |> List.length
    line (sprintf "Tier disagreements (scenarios that pass on one tier and not the other): %d (pass on baseline only: %d, on HL only: %d)."
            disagree.Length bOnly (disagree.Length - bOnly))
    line ""
    line "## By directory"
    line ""
    line "| directory | files | baseline | hl |"
    line "|---|---|---|---|"
    let groups depth = files |> List.groupBy (dirKey depth) |> List.sortBy fst
    for (d, fs) in groups 2 do
        line (sprintf "| %s | %d | %s | %s |" d fs.Length (pct (rate bf fs)) (pct (rate hf fs)))
    line ""
    line "## Top 30 failing directories (by baseline failures; three levels, four under a prototype)"
    line ""
    line "| directory | baseline failing | hl failing | files |"
    line "|---|---|---|---|"
    let fails m fs = fs |> List.filter (fun f -> st m f = "fail") |> List.length
    for (d, fs) in groups 3 |> List.sortByDescending (fun (_, fs) -> fails bf fs, fails hf fs) |> List.truncate 30 do
        line (sprintf "| %s | %d | %d | %d |" d (fails bf fs) (fails hf fs) fs.Length)
    line ""
    line "## By feature tag"
    line ""
    line "| feature | files | baseline | hl |"
    line "|---|---|---|---|"
    let byFeature =
        files |> List.collect (fun f -> features.[f] |> List.distinct |> List.map (fun t -> t, f))
        |> List.groupBy fst |> List.map (fun (t, xs) -> t, xs |> List.map snd) |> List.sortBy fst
    for (t, fs) in byFeature do
        line (sprintf "| %s | %d | %s | %s |" t fs.Length (pct (rate bf fs)) (pct (rate hf fs)))
    line ""
    line "## Host"
    line ""
    line "Every case runs in a fresh world (Js.Program.resetEngineForTesting) inside a worker process; the harness"
    line "(assert.js, sta.js, doneprintHandle.js for async tests, then the listed includes) is concatenated before the"
    line "test, with `\"use strict\";` in front for the strict run. Module tests run the harness as a classic script, then"
    line "the test file through the engine's module loader (Js.Program.runModuleToString), which resolves imports from files."
    line "On the HL tier a passing case must show an HL/CPS compile in its compile log (module tests excepted)."
    line ""
    line "`$262` provides `global`, `gc` (`__forceMinorGC`), `evalScript` (indirect eval: a script's `let`/`const` do"
    line "not reach the global lexical scope as a real evalScript's would) and `detachArrayBuffer` (through"
    line "`ArrayBuffer.prototype.transfer`, which the engine does not have yet, so it throws a TypeError)."
    line "Missing: `createRealm`, `agent`, `IsHTMLDDA`, `AbstractModuleSource`; files that use them are skipped (below)."
    line ""
    line "## Skipped"
    line ""
    line "| reason | scenarios (baseline) |"
    line "|---|---|"
    for (why, rs) in b |> List.filter (fun r -> r.Status = "skip") |> List.groupBy (fun r -> r.Reason) |> List.sortByDescending (fun (_, rs) -> rs.Length) do
        line (sprintf "| %s | %d |" why rs.Length)
    File.WriteAllText(outPath, sb.ToString())
    printfn "wrote %s" outPath
    match opt "--disagree" argv with
    | Some p ->
        use w = new StreamWriter(p, false, Text.UTF8Encoding(false))
        w.WriteLine "# path<TAB>mode<TAB>baseline status<TAB>hl status<TAB>baseline reason<TAB>hl reason"
        for (br, hr) in disagree |> List.sortBy (fun (r, _) -> r.Path, r.Mode) do
            w.WriteLine(sprintf "%s\t%s\t%s\t%s\t%s\t%s" br.Path br.Mode br.Status hr.Status br.Reason hr.Reason)
        printfn "wrote %s (%d disagreements)" p disagree.Length
    | None -> ()
    0
