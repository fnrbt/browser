#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
#r "Engine.Host.dll"
open System
open System.IO
open System.Diagnostics
open Browser

// fc-match is the serial reference, including the families of a substituted face.
let scalar spec =
    let psi = ProcessStartInfo("fc-match", UseShellExecute=false, RedirectStandardOutput=true)
    for arg in ["--format=%{file}\\n%{family}"; spec] do psi.ArgumentList.Add arg
    use p = Process.Start psi
    let lines = p.StandardOutput.ReadToEnd().Split('\n')
    p.WaitForExit()
    if p.ExitCode<>0 || lines.Length<>2 then failwithf "fontconfig refused %s" spec
    File.ReadAllBytes(lines.[0]), (lines.[1].Split(',') |> Array.map (fun s -> s.Trim()) |> List.ofArray)
let specs = [|"serif"; "monospace:bold"; "No-Such-Family-Font-Batch-Test"; "sans-serif:italic"; "serif"; "SERIF"|]
let answers = FontCache.systemMatches specs
Array.iter2 (fun spec (answer:Fonts.SystemMatch) ->
    let bytes, families = scalar spec
    if families<>answer.Families || not (answer.Face |> Option.bind FontCache.bytesOf |> Option.exists (fun actual -> actual.AsSpan().SequenceEqual(bytes))) then
        failwithf "%s chose a different face or fallback families from serial fontconfig" spec) specs answers
if answers.[0].Face<>answers.[4].Face || answers.[0].Face<>answers.[5].Face then failwith "duplicate or case variant changed face handle"
let reversed=FontCache.systemMatches (Array.rev specs)
if Array.rev answers<>reversed then failwith "warm batch reordered or changed its answers"
printfn "PASS batched and serial fontconfig agree on face bytes, fallback families, duplicate handles and warm order"
