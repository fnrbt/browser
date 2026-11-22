// Run under tools/heavy.sh after building wasm/Wasm.fsproj. No page limits are relaxed.
// Arguments: DECODER [list | batch:N | body:N]. No selector runs the original batches.
// `list` prints the populated size bands and their selectors without compiling any body.
// Run one selector per fresh FSI process when comparing whole-process high-water marks.
#r "../wasm/bin/Debug/net10.0/Wasm.dll"
open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open WasmEngine.Ast
open WasmEngine.Validation

let path, experiment =
    match fsi.CommandLineArgs |> Array.tail with
    | [|path|] -> path, None
    | [|path; selector|] -> path, Some selector
    | _ -> failwith "Usage: wasm-avif-compile-profile.fsx DECODER [list | batch:N | body:N]"
let bytes = File.ReadAllBytes(path)
if Convert.ToHexStringLower(SHA256.HashData bytes) <> "5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47" then
    failwith "Expected the pinned @jsquash/avif decoder"
let decoder = WasmEngine.Parser.parse bytes
let signatures = List.toArray decoder.Types
let rec isLeaf = function
    | Call _ | CallIndirect _ | GlobalGet _ | GlobalSet _ -> false
    | Block(_, body) | Loop(_, body) -> List.forall isLeaf body
    | If(_, yes, no) -> List.forall isLeaf yes && List.forall isLeaf no
    | _ -> true

// Preserve body instructions and locals. Export every selected function to keep it live.
// The small module supplies private memory; nothing invokes these functions or decodes an image.
let slice candidates =
    let types = candidates |> List.map (fun (_, (f:Func)) -> f.TypeIdx) |> List.distinct
    let remap = List.indexed types |> List.map (fun (i,t) -> t,i) |> Map.ofList
    let code = candidates |> List.map (fun (_,f) -> { f with TypeIdx = remap.[f.TypeIdx] })
    { emptyModule with Types = types |> List.map (fun i -> signatures.[i]); Code = code
                       Functions = code |> List.map (fun f -> f.TypeIdx); Memories = [{Min=1; Max=Some 1}]
                       Exports = candidates |> List.mapi (fun i (ordinal,_) -> {Name=string ordinal; Desc=ExportFunc i}) }
    |> WasmEngine.Gen.generate
let candidates =
    decoder.Code |> List.indexed |> List.filter (fun (_,f) ->
        let t = signatures.[f.TypeIdx]
        List.forall ((=) I32) t.Params && List.forall ((=) I32) t.Results && List.forall isLeaf f.Body)
    |> List.filter (fun f -> validate (slice [f]) |> Result.isOk)
printfn "admitted standalone leaf definitions=%d" candidates.Length

// Count decoded AST instructions, including nested control bodies, not bytes of immediates.
// Each populated power-of-two band contributes its largest leaf (earliest ordinal breaks ties).
let rec bodyNodes instructions =
    instructions |> List.sumBy (function
        | Block(_, body) | Loop(_, body) -> 1 + bodyNodes body
        | If(_, yes, no) -> 1 + bodyNodes yes + bodyNodes no
        | _ -> 1)
let rec bandUpper n = if n <= 1 then 1 else 2 * bandUpper ((n+1)/2)
let bands =
    candidates |> List.map (fun ((_, f) as entry) -> bodyNodes f.Body, entry)
    |> List.groupBy (fun (nodes, _) -> bandUpper nodes)
    |> List.map (fun (upper, entries) ->
        let nodes, (ordinal, f) = entries |> List.maxBy (fun (n, (i, _)) -> n, -i)
        upper, (nodes, (ordinal, f)))
    |> Map.ofList
let batches = [1;8;16;32;64]

let profile label selected =
    let rec fit fs =
        let input = slice fs
        match validate input with
        | Ok m -> input.Length, m, List.length fs
        | Error reason when List.length fs <= 1 -> failwith reason
        | Error _ -> fit (List.take (List.length fs - 1) fs)
    let size, validated, leaves = fit selected
    let allocated = GC.GetAllocatedBytesForCurrentThread()
    let timer = Stopwatch.StartNew()
    use compiled = new WasmEngine.Compile.CompiledModule(validated)
    timer.Stop()
    let delta = GC.GetAllocatedBytesForCurrentThread() - allocated
    use processInfo = Process.GetCurrentProcess()
    printfn "%s leaves=%d input-bytes=%d compile-ms=%.1f managed-allocated-MiB=%.2f whole-process-peak-working-set-MiB=%.2f"
        label leaves size timer.Elapsed.TotalMilliseconds (float delta/1048576.) (float processInfo.PeakWorkingSet64/1048576.)

let batch n = profile (sprintf "batch:%d" n) (List.truncate n candidates)
let bodyLabel upper nodes ordinal =
    sprintf "body:%d band-nodes=%d..%d body-nodes=%d decoder-code-ordinal=%d"
        upper (if upper = 1 then 0 else upper/2+1) upper nodes ordinal
match experiment with
| None -> List.iter batch batches // first batch includes managed compiler warmup
| Some "list" ->
    for n in batches do printfn "batch:%d" n
    for KeyValue(upper, (nodes, (ordinal, _))) in bands do
        printfn "%s" (bodyLabel upper nodes ordinal)
| Some selector ->
    match batches |> List.tryFind (fun n -> selector = sprintf "batch:%d" n) with
    | Some n -> batch n
    | None ->
        match bands |> Map.tryFindKey (fun upper _ -> selector = sprintf "body:%d" upper) with
        | Some upper ->
            let nodes, ((ordinal, _) as entry) = bands.[upper]
            profile (bodyLabel upper nodes ordinal) [entry]
        | None -> failwithf "Unknown experiment %s; use list to see available selectors" selector
