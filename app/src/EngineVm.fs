/// The rendering engine in the VM (docs/ARCHITECTURE-BOUNDARY.md, plan for item 5), step 1: the
/// engine compiled at build time into the runtime snapshot, and the oracle that compares it with
/// the .NET build of the engine.
///
/// The VM engine lives in its own snapshot, under both language packs (JS and F#), next to the
/// binaries: `js-runtime-blv4.fsharp+javascript.snap`. It holds the JS runtime, the browser's
/// QuoteLang installers and the engine's entry points (engine/vm/VmEntry.fs). The default
/// launch, JS only, keeps its own snapshot. The F# compiler (FCS) only runs in the build step,
/// loaded from its own directory; the app never references it.
module App.EngineVm

open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices

/// The snapshot thunk label of the oracle's static render (VmEntry.renderStaticOracle).
let private renderStaticOracleLabel = "engine-render-static-oracle"

/// The VM engine's sources, relative to the repository: the corpus, then its entry points.
let private engineSources (repoRoot: string) =
    [| Path.Combine(repoRoot, "engine", "Engine.fsproj")
       Path.Combine(repoRoot, "engine", "vm", "VmEntry.fs") |]

/// Both packs, before the runtime is initialized: the VM engine's snapshot is keyed on them (the
/// JS pack is otherwise installed by the runtime's initialization, after the snapshot is chosen).
let private installPacks () =
    Js.Runtime.FSharpRuntimeBuiltins.install ()
    Js.IR.Backend.install Js.JavaScriptBackend.Pack.pack

/// Build step (app/App.fsproj, target EngineSnapshot): the runtime and the browser installers under
/// both packs, then the engine's entry points compiled by the FCS front-end loaded from
/// `compilerDll`, all saved in the VM engine's snapshot.
let buildEngineSnapshot (compilerDll: string) (repoRoot: string) : int =
    let sw = Diagnostics.Stopwatch.StartNew()
    for var in [ "JS_HEAP_SIZE_MB"; "JS_GC_NURSERY_KB"; "JS_GC_STRESS"; "JS_GC_POISON"
                 "JS_SNAPSHOT_LOAD"; "JS_SNAPSHOT_SAVE"; "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_ALLOW_STALE" ] do
        Environment.SetEnvironmentVariable(var, null)
    installPacks ()
    // A snapshot written by an earlier build would be loaded and kept: this step is run because an
    // input changed (the compiler or the engine's sources, which the key does not see), so start cold.
    let snapPath = Js.Program.runtimeSnapshotPath ()
    if File.Exists snapPath then File.Delete snapPath
    let _, installerThunks = App.BrowserDomBridge.prepareRuntimeSnapshot ()
    let tRuntime = sw.ElapsedMilliseconds
    // The compiler's own dependencies (FCS) resolve from its directory; the ones the app shares
    // (the backend, the runtime, the engine, FSharp.Core) are the app's, already loaded.
    let compilerDir = Path.GetDirectoryName(Path.GetFullPath compilerDll)
    AppDomain.CurrentDomain.add_AssemblyResolve(ResolveEventHandler(fun _ args ->
        let candidate = Path.Combine(compilerDir, AssemblyName(args.Name).Name + ".dll")
        if File.Exists candidate then Assembly.LoadFrom candidate else null))
    let compiler = Assembly.LoadFrom(Path.GetFullPath compilerDll)
    let compileEntry = compiler.GetType("FSharpLayoutCompiler.Program").GetMethod("compileEntryForSnapshot")
    let addr = compileEntry.Invoke(null, [| box (engineSources repoRoot); box "renderStaticOracle" |]) :?> int64
    let tEngine = sw.ElapsedMilliseconds - tRuntime
    Js.Program.recaptureRuntimeImageForCurrentWorld ()
    let thunks =
        let existing = Js.Program.tryGetLoadedRuntimeThunkAddresses () |> Option.defaultValue [||]
        Array.append (existing |> Array.filter (fun (label, _) -> label <> renderStaticOracleLabel)) [| renderStaticOracleLabel, addr |]
    let jit = Js.Program.ensureJitInitialized ()
    Js.Program.saveRuntimeSnapshotWithQuoteLangExtension jit thunks
    // Self-test after the snapshot is written: the entry run once in this process on a small document.
    let selfTest =
        Browser.SharedMemory.setEngineInput (Text.Encoding.Unicode.GetBytes(string (char 200) + string (char 100) + "<p>self test</p>"))
        let thunk = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
        let chain = Js.Compile.Compile.runWithHeapNamed renderStaticOracleLabel thunk
        Browser.SharedMemory.setEngineInput [||]
        if chain <= 0L then sprintf "returned %d" chain
        else
            match Browser.SharedMemory.readImmutableBufferChain (int chain) with
            | Some bytes ->
                Browser.SharedMemory.releaseImmutableBufferChain (int chain) |> ignore
                let text = Text.Encoding.UTF8.GetString bytes
                sprintf "%d ops, first: %s" (text.Split('\n').Length) (text.Split('\n').[0])
            | None -> sprintf "chain %d missing" chain
    printfn "[engine-snapshot] self-test (in this process): %s" selfTest
    let saved =
        Js.Program.tryGetLoadedRuntimeThunkAddresses ()
        |> Option.exists (Array.exists (fun (label, _) -> label = renderStaticOracleLabel))
    printfn "[engine-snapshot] %s %s: %d installer thunks, engine entry 0x%X; runtime+installers %d ms, engine (FCS) %d ms"
        (if saved then "ready" else "FAILED") snapPath installerThunks addr tRuntime tEngine
    if saved then 0 else 1

// ---------------------------------------------------------------------------
// The oracle: one document through both engines, display lists compared.
// ---------------------------------------------------------------------------

let private readInput (source: string) : string =
    if source.StartsWith("http://") || source.StartsWith("https://") then
        use client = new Net.Http.HttpClient()
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) browser-engine-diff")
        client.GetStringAsync(source).GetAwaiter().GetResult()
    else
        File.ReadAllText source

let private renderDotNet (html: string) (width: int) (height: int) : string * float =
    Browser.StaticRender.installOracleHost ()
    let sw = Diagnostics.Stopwatch.StartNew()
    let text = Browser.StaticRender.toText (Browser.StaticRender.render html (float width) (float height))
    text, sw.Elapsed.TotalMilliseconds

/// The VM engine's static render, from the snapshot. Never compiles the engine: without the
/// snapshot's entry it fails and says why. The document goes in through the engine's input chain
/// (viewport size, then the HTML, as UTF-16 code units) and the display list comes back as a host
/// buffer (UTF-8), whose chain the entry returns.
let private renderVm (html: string) (width: int) (height: int) : Result<string * float, string> =
    installPacks ()
    // The host primitives the entry calls (and the browser installers, from the snapshot).
    App.BrowserDomBridge.prepareRuntimeSnapshot () |> ignore
    match Js.Program.tryGetLoadedRuntimeThunkAddresses () |> Option.bind (Array.tryFind (fun (l, _) -> l = renderStaticOracleLabel)) with
    | None ->
        Error (sprintf "the VM engine's snapshot (%s) has no %s entry: build the app (target EngineSnapshot)"
                   (Js.Program.runtimeSnapshotPath ()) renderStaticOracleLabel)
    | Some (_, addr) ->
        let input = Text.Encoding.Unicode.GetBytes(string (char width) + string (char height) + html)
        Browser.SharedMemory.setEngineInput input
        let thunk = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
        let sw = Diagnostics.Stopwatch.StartNew()
        let chain = Js.Compile.Compile.runWithHeapNamed renderStaticOracleLabel thunk
        let ms = sw.Elapsed.TotalMilliseconds
        Browser.SharedMemory.setEngineInput [||]
        if chain < 0L then Error "the VM engine threw an exception that nothing caught"
        elif chain = 0L then Error "the VM engine returned no display list"
        else
            match Browser.SharedMemory.readImmutableBufferChain (int chain) with
            | Some bytes ->
                Browser.SharedMemory.releaseImmutableBufferChain (int chain) |> ignore
                Ok (Text.Encoding.UTF8.GetString bytes, ms)
            | None -> Error (sprintf "the VM engine's display list (chain %d) is missing" chain)

/// `App --engine-diff <file|url> [width height] [--out dir]`: the document rendered statically by
/// the .NET engine and by the VM engine, under the same host (StaticRender.installOracleHost),
/// and the display lists compared in canonical form. Exit 0 when they are equal.
let engineDiff (args: string list) : int =
    let rec parse (acc: string list) (out: string option) (rest: string list) =
        match rest with
        | "--out" :: dir :: tail -> parse acc (Some dir) tail
        | x :: tail -> parse (acc @ [ x ]) out tail
        | [] -> acc, out
    let positional, outDir = parse [] None args
    match positional with
    | [] ->
        eprintfn "usage: App --engine-diff <file|url> [width height] [--out dir]"
        2
    | source :: rest ->
        let width, height =
            match rest with
            | w :: h :: _ -> int w, int h
            | _ -> 1024, 768
        let html = readInput source
        let netText, netMs = renderDotNet html width height
        match renderVm html width height with
        | Error why ->
            eprintfn "[engine-diff] VM engine: %s" why
            2
        | Ok (vmText, vmMs) ->
            match outDir with
            | Some dir ->
                Directory.CreateDirectory dir |> ignore
                File.WriteAllText(Path.Combine(dir, "dotnet.displaylist"), netText)
                File.WriteAllText(Path.Combine(dir, "vm.displaylist"), vmText)
            | None -> ()
            let a = netText.Split('\n')
            let b = vmText.Split('\n')
            let n = min a.Length b.Length
            let differing = [ for i in 0 .. n - 1 do if a.[i] <> b.[i] then yield i ]
            let total = differing.Length + abs (a.Length - b.Length)
            printfn "[engine-diff] %s at %dx%d: .NET %d ops in %.1f ms, VM %d ops in %.1f ms, %d differing"
                source width height a.Length netMs b.Length vmMs total
            for i in differing |> List.truncate 20 do
                printfn "  op %d" i
                printfn "    .NET %s" a.[i]
                printfn "    VM   %s" b.[i]
            if a.Length <> b.Length then
                printfn "  lengths differ: .NET %d ops, VM %d ops" a.Length b.Length
            if total = 0 then 0 else 1
