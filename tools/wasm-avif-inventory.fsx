// Trusted workload inspection only. Build wasm/Wasm.fsproj first.
#r "../wasm/bin/Debug/net10.0/Wasm.dll"
open System
open System.IO
open System.Security.Cryptography
open Microsoft.FSharp.Reflection
open WasmEngine.Ast

let bytes = File.ReadAllBytes(fsi.CommandLineArgs.[1])
if Convert.ToHexStringLower(SHA256.HashData bytes) <> "5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47" then
    failwith "Expected the pinned @jsquash/avif@2.1.1 decoder"
if not (WasmEngine.Validation.isValidBinary bytes) then failwith "Full decoder failed checked binary validation"
match WasmEngine.Validation.validate bytes with
| Error reason -> printfn "binary validation=pass; native admission=rejected (%s)" reason
| Ok _ -> printfn "binary validation=pass; native admission=pass (not compiled or executed)"
let m = WasmEngine.Parser.parse bytes
let cases = FSharpType.GetUnionCases typeof<Instr>
let tag = FSharpValue.PreComputeUnionTagReader typeof<Instr>
let counts = Array.zeroCreate<int> cases.Length
let importedFunctions = m.Imports |> List.sumBy (fun imp -> match imp.Desc with ImportFunc _ -> 1 | _ -> 0)
let calls = Array.init m.Code.Length (fun _ -> Collections.Generic.HashSet<int>())
let rec count owner op =
    let index = tag op
    counts.[index] <- counts.[index] + 1
    match op with
    | Block(_,body) | Loop(_,body) -> 1 + List.sumBy (count owner) body
    | If(_,yes,no) -> 1 + List.sumBy (count owner) yes + List.sumBy (count owner) no
    | Call target when target >= importedFunctions ->
        calls.[owner].Add(target - importedFunctions) |> ignore
        1
    | _ -> 1
let largestBody = m.Code |> List.mapi (fun i fn -> List.sumBy (count i) fn.Body) |> List.max
printfn "bytes=%d types=%d imports=%d functions=%d tables=%A memory=%A globals=%d exports=%d elements=%d data=%d" bytes.Length m.Types.Length m.Imports.Length m.Code.Length m.Tables m.Memories m.Globals.Length m.Exports.Length m.Elements.Length m.Data.Length
printfn "AST instructions (excluding end/else markers): total=%d max/body=%d" (Array.sum counts) largestBody
for info in cases do
    if counts.[info.Tag] > 0 then printfn "%s %d" info.Name counts.[info.Tag]
for imp in m.Imports do
    match imp.Desc with
    | ImportFunc index -> printfn "import %s.%s: %A" imp.Module imp.Name m.Types.[index]
    | other -> printfn "import %s.%s: %A" imp.Module imp.Name other
for exp in m.Exports do printfn "export %s: %A" exp.Name exp.Desc

// A JS-visible table makes even unnamed final targets part of the call boundary.
let typeIds =
    (m.Imports |> List.choose (fun imp -> match imp.Desc with ImportFunc i -> Some i | _ -> None))
    @ m.Functions |> List.toArray
let signatures = List.toArray m.Types
let slots = Array.create m.Tables.Head.Limits.Min -1
for elem in m.Elements do
    match elem.TableIdx, elem.Offset with
    | 0, [I32Const first] -> elem.FuncIdxs |> List.iteri (fun i fn -> slots.[int first + i] <- fn)
    | _ -> failwith "Unexpected pinned decoder element segment"
let initialized = slots |> Array.filter ((<>) -1)
let wide fn =
    let signature = signatures.[typeIds.[fn]]
    List.exists ((<>) I32) signature.Params || List.exists ((<>) I32) signature.Results
printfn "initialized table slots=%d/%d distinct-targets=%d slots-needing-non-i32-JS-boundary=%d"
    initialized.Length slots.Length (Array.distinct initialized).Length (Array.filter wide initialized).Length
for signature, group in initialized |> Array.filter wide |> Array.groupBy (fun fn -> signatures.[typeIds.[fn]]) do
    printfn "wide table signature %A -> %A: %d slots" signature.Params signature.Results group.Length

// Direct calls only: an edge here proves the static acyclic policy cannot
// admit this code; the census does not assert a runtime recursion depth.
let state = Array.zeroCreate<byte> calls.Length
let active = ResizeArray<int>()
let mutable cycle : int[] option = None
let rec visit f =
    if state.[f] = 0uy then
        state.[f] <- 1uy
        active.Add f
        for next in calls.[f] do
            if state.[next] = 1uy && cycle.IsNone then
                let start = active.IndexOf next
                cycle <- Some [| for i in start .. active.Count - 1 -> active.[i] + importedFunctions
                                 yield next + importedFunctions |]
            elif state.[next] = 0uy then visit next
        active.RemoveAt(active.Count - 1)
        state.[f] <- 2uy
for exp in m.Exports do
    match exp.Desc with ExportFunc i when i >= importedFunctions -> visit (i - importedFunctions) | _ -> ()
let report roots =
    printfn "direct calls from %s: reachable=%d/%d first-cycle=%A (module function indices; excludes indirect edges and imports)"
        roots (state |> Array.sumBy (fun b -> if b = 2uy then 1 else 0)) calls.Length cycle
report "function exports"
for element in m.Elements do
    for f in element.FuncIdxs do
        if f >= importedFunctions then visit (f - importedFunctions)
report "function exports and element functions"
for f = 0 to calls.Length - 1 do visit f
report "all definitions"
