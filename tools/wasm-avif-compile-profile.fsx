// Run under tools/heavy.sh after building wasm/Wasm.fsproj. No page limits are relaxed.
#r "../wasm/bin/Debug/net10.0/Wasm.dll"
open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open WasmEngine.Ast
open WasmEngine.Validation

let bytes = File.ReadAllBytes(fsi.CommandLineArgs.[1])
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

let profile count =
    let rec fit fs =
        let input = slice fs
        match validate input with
        | Ok m -> input.Length, m, List.length fs
        | Error reason when List.length fs <= 1 -> failwith reason
        | Error _ -> fit (List.take (List.length fs - 1) fs)
    let size, validated, leaves = fit (List.truncate count candidates)
    let allocated = GC.GetAllocatedBytesForCurrentThread()
    let timer = Stopwatch.StartNew()
    use compiled = new WasmEngine.Compile.CompiledModule(validated)
    timer.Stop()
    printfn "leaves=%d input-bytes=%d compile-ms=%.1f managed-allocated-MiB=%.2f" leaves size timer.Elapsed.TotalMilliseconds (float (GC.GetAllocatedBytesForCurrentThread()-allocated)/1048576.)
profile 1 // includes managed compiler warmup
for n in [8;16;32;64] do profile n
