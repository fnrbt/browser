#load "../../rbt-compiler/stdlib/Trig.fs"
#load "src/SnapshotLoader.fs"

open System
open System.IO
open Platform.SnapshotLoader

let outPath =
    if fsi.CommandLineArgs.Length > 1 && not (String.IsNullOrWhiteSpace fsi.CommandLineArgs.[1]) then
        fsi.CommandLineArgs.[1]
    else
        "/tmp/browser-oracle.rvm1"

let snapPath =
    Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "app", "bin", "Debug", "net10.0", "js-runtime-blv4.fsharp+javascript.snap"))

if not (File.Exists snapPath) then
    eprintfn "ERROR: snapshot not found at %s" snapPath
    exit 1

let sw = System.Diagnostics.Stopwatch.StartNew()
let snapBytes = File.ReadAllBytes snapPath
match parseSnapshot snapBytes with
| SnapErr e ->
    eprintfn "ERROR: parseSnapshot failed: %s" e
    exit 1
| SnapOk img ->
    let trampBaseVa = importSlotsTableBase - int64 pageSize
    match planVmLayout img trampBaseVa with
    | SnapErr e ->
        eprintfn "ERROR: planVmLayout failed: %s" e
        exit 1
    | SnapOk (regions, entryShimVa, _mappings) ->
        let html = "<p>hello rbt-os</p>"
        let css = "p { color: red; }"
        let inputReq = encodeStaticOracleRequest html css 200 100
        let pack = exportRvm1Pack regions entryShimVa runtimeStackBaseVa img.ImportSlots inputReq
        let outDir = Path.GetDirectoryName(Path.GetFullPath outPath)
        if not (String.IsNullOrEmpty outDir) && not (Directory.Exists outDir) then
            Directory.CreateDirectory outDir |> ignore
        File.WriteAllBytes(outPath, pack)
        sw.Stop()
        let mutable totalPages = 0
        printfn "[rvm1-export] snapshot: %s (%d bytes)" snapPath snapBytes.Length
        printfn "[rvm1-export] output:   %s (%d bytes, %.2f MB) in %dms" outPath pack.Length (float pack.Length / 1048576.0) sw.ElapsedMilliseconds
        printfn "[rvm1-export] entryVa:  0x%012X" entryShimVa
        printfn "[rvm1-export] stackVa:  0x%012X (pages=%d, StackLimit=0x%012X, stackTop16=0x%012X)"
            runtimeStackBaseVa runtimeStackPages (runtimeStackBaseVa + runtimeStackGuardBytes) (runtimeStackBaseVa + int64 (runtimeStackPages * pageSize - 16))
        printfn "[rvm1-export] slots:    %d" img.ImportSlots.Length
        printfn "[rvm1-export] inputLen: %d bytes" inputReq.Length
        printfn "[rvm1-export] regions:  %d" regions.Length
        for r in regions do
            let mutable dlen = r.Bytes.Length
            while dlen > 0 && r.Bytes.[dlen - 1] = 0uy do
                dlen <- dlen - 1
            totalPages <- totalPages + r.Pages
            printfn "  VA=0x%012X pages=%5d %s rawBytes=%8d trimmedDataLen=%8d"
                r.UserVa r.Pages (if r.Writable then "RW" else "RX") r.Bytes.Length dlen
        printfn "[rvm1-export] total virtual pages: %d (%.2f MiB)" totalPages (float totalPages * 4096.0 / 1048576.0)
