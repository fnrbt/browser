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
let m = WasmEngine.Parser.parse bytes
let cases = FSharpType.GetUnionCases typeof<Instr>
let tag = FSharpValue.PreComputeUnionTagReader typeof<Instr>
let counts = Array.zeroCreate<int> cases.Length
let rec count op =
    let index = tag op
    counts.[index] <- counts.[index] + 1
    match op with
    | Block(_,body) | Loop(_,body) -> 1 + List.sumBy count body
    | If(_,yes,no) -> 1 + List.sumBy count yes + List.sumBy count no
    | _ -> 1
let largestBody = m.Code |> List.map (fun fn -> List.sumBy count fn.Body) |> List.max
printfn "bytes=%d types=%d imports=%d functions=%d tables=%A memory=%A globals=%d exports=%d elements=%d data=%d" bytes.Length m.Types.Length m.Imports.Length m.Code.Length m.Tables m.Memories m.Globals.Length m.Exports.Length m.Elements.Length m.Data.Length
printfn "AST instructions (excluding end/else markers): total=%d max/body=%d" (Array.sum counts) largestBody
for info in cases do
    if counts.[info.Tag] > 0 then printfn "%s %d" info.Name counts.[info.Tag]
for imp in m.Imports do
    match imp.Desc with
    | ImportFunc index -> printfn "import %s.%s: %A" imp.Module imp.Name m.Types.[index]
    | other -> printfn "import %s.%s: %A" imp.Module imp.Name other
for exp in m.Exports do printfn "export %s: %A" exp.Name exp.Desc
