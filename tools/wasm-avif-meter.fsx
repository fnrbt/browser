// Trusted diagnostic copy only; after building wasm/Wasm.fsproj, run:
// tools/heavy.sh dotnet fsi tools/wasm-avif-meter.fsx PACKAGE/codec/dec/avif_dec.wasm /tmp/meter.wasm
// tools/heavy.sh node tools/wasm-avif-meter.mjs PACKAGE /tmp/meter.wasm
#r "../wasm/bin/Debug/net10.0/Wasm.dll"
open System
open System.IO
open System.Security.Cryptography
open WasmEngine.Ast

let bytes = File.ReadAllBytes fsi.CommandLineArgs.[1]
if Convert.ToHexStringLower(SHA256.HashData bytes) <> "5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47" then failwith "Unexpected decoder"
let m = WasmEngine.Parser.parse bytes
let imports = m.Imports |> List.map (fun i -> match i.Desc with ImportFunc t -> t | _ -> failwith "Expected only imported functions")
let signatures = List.toArray m.Types
let entries, work, loops, depth, peak = m.Globals.Length, m.Globals.Length+1, m.Globals.Length+2, m.Globals.Length+3, m.Globals.Length+4
let counters = ["entries",entries; "work",work; "loops",loops; "depth",depth; "peak",peak]
let add i n = [GlobalGet i; I64Const n; I64Add; GlobalSet i]
let entry cost = add entries 1L @ add work (int64 cost) @ add depth 1L @ [GlobalGet depth; GlobalGet peak; I64GtU; If(BlockEmpty,[GlobalGet depth; GlobalSet peak],[])]
let resultBlock t = match signatures.[t].Results with [] -> BlockEmpty | [r] -> BlockVal r | _ -> failwith "Unexpected multiple results"
// Every original call of an import uses a metered wrapper, including calls through tables.
let remap i = if i < imports.Length then imports.Length + m.Code.Length + i else i
let rec count ops = ops |> List.sumBy (function Block(_,b) | Loop(_,b) -> 1 + count b | If(_,a,b) -> 1 + count a + count b | _ -> 1)
// The added outer block takes the old implicit function label's place; existing
// branch indices need no adjustment. Return branches to that block with its result.
let rec meter nesting ops = ops |> List.map (function
    | Block(t,b) -> Block(t,meter (nesting+1) b)
    | Loop(t,b) -> Loop(t,add loops 1L @ meter (nesting+1) b)
    | If(t,a,b) -> If(t,meter (nesting+1) a,meter (nesting+1) b)
    | Return -> Br nesting
    | Call i -> Call(remap i)
    | other -> other)
let code = m.Code |> List.map (fun f ->
    let locals = f.Locals |> List.sumBy (fun l -> l.Count)
    let charge = max 1 (count f.Body + locals + signatures.[f.TypeIdx].Params.Length)
    { f with Body = entry charge @ [Block(resultBlock f.TypeIdx,meter 0 f.Body)] @ add depth -1L })
let wrappers = imports |> List.mapi (fun i t ->
    let args = signatures.[t].Params |> List.mapi (fun n _ -> LocalGet n)
    { TypeIdx=t; Locals=[]; Body=entry (1 + args.Length) @ args @ [Call i] @ add depth -1L })
let exports = m.Exports |> List.map (fun e -> match e.Desc with ExportFunc i -> { e with Desc=ExportFunc(remap i) } | _ -> e)
let instrumented =
    { m with Code=code @ wrappers; Functions=m.Functions @ imports
             Globals=m.Globals @ (counters |> List.map (fun _ -> { Type={ValType=I64; Mutable=true}; Init=[I64Const 0L] }))
             Exports=exports @ (counters |> List.map (fun (name,i) -> {Name="meter_"+name; Desc=ExportGlobal i}))
             Elements=m.Elements |> List.map (fun e -> { e with FuncIdxs=List.map remap e.FuncIdxs }) }
if m.Start.IsSome then failwith "Unexpected start function"
File.WriteAllBytes(fsi.CommandLineArgs.[2], WasmEngine.Gen.generate instrumented)
